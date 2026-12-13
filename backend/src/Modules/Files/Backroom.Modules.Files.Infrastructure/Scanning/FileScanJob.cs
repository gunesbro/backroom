using System.Collections.Concurrent;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.Modules.Files.Application.Scanning;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Files.Infrastructure.Scanning;

/// <summary>
/// Scans completed uploads for malware (docs/contracts/phase-2.md, flow 6, step 3; docs/adr/0010). No database
/// connection is held while a file is scanned: each run of the job (as the maintenance role, in one short transaction)
/// (1) applies the outcomes of scans that finished since the last run, with updates that only touch rows still in
/// <c>scanning</c>, and (2) claims the files that are due: <c>scan_attempts</c> goes up and <c>scan_next_at</c> moves
/// ahead by an exponential backoff (5 minutes, doubling), so a file the scanner cannot answer for never blocks the
/// files behind it, and another worker does not take it meanwhile. The claimed files are scanned in the background, at
/// most <see cref="Concurrency"/> at a time, streamed from storage to <see cref="IFileScanner"/>; their outcomes wait
/// in memory for the next run (a lost outcome only means a retry after the backoff).
/// A rejection also tells the uploader (<c>FileRejected</c>, ids and a reason code only), and a clean file its uploader (<c>FileReady</c>: ids, status and kind): the notices are collected when the update ran and sent by <see cref="AfterCommitAsync"/> right after the runner committed the batch (a rollback sends nothing). Before sending, the job keeps only the files the database still shows as <c>rejected</c> or <c>ready</c>/<c>attached</c>; if that check fails the notices wait for the next run. They go out from the background, so a slow backplane does not hold a connection (a lost notice only means the uploader finds the state when looking).
/// A clean file becomes <c>ready</c>. An infected one, one whose object is gone, and one that failed
/// <see cref="MaxAttempts"/> times become <c>rejected</c> and their object is deleted. When the scanner itself cannot
/// be reached the attempt is given back and claiming pauses for <see cref="OutagePause"/>: an outage never rejects
/// files, and a file stays <c>scanning</c> and unserved until a scan answers. The role reads no name or type. Logs carry
/// ids only.
/// </summary>
internal sealed partial class FileScanJob : IMaintenanceJob, IMaintenanceBacklog, IMaintenanceAfterCommit, IDisposable
{
    public const string JobName = "files.file-scan";

    /// <summary>Scans at once; the maintenance pool's two connections are not involved.</summary>
    public const int Concurrency = 4;

    /// <summary>Attempts a file gets before it is rejected.</summary>
    public const int MaxAttempts = 5;

    /// <summary>How long claiming stops after the scanner could not be reached.</summary>
    public static readonly TimeSpan OutagePause = TimeSpan.FromSeconds(30);

    private const int ClaimLimit = 16;

    // Claims due rows (by files_scanning_idx), skipping rows another worker holds: $1 now, $2 limit. The backoff is 5
    // minutes doubled for every earlier attempt (at most 2^6), which also exceeds the scan timeout, so a running scan
    // is never claimed again.
    private const string ClaimSql = """
        WITH due AS MATERIALIZED (
            SELECT id FROM files.files
            WHERE status = 'scanning' AND scan_next_at <= $1
            ORDER BY scan_next_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE files.files f
        SET scan_attempts = f.scan_attempts + 1,
            scan_next_at = $1 + make_interval(secs => 300 * power(2, LEAST(f.scan_attempts, 6)))
        FROM due
        WHERE f.id = due.id
        RETURNING f.id, f.org_id, f.storage_key, f.size, f.scan_attempts
        """;

    // A clean image is due for its thumbnails at once (Phase 2 step 25: files.thumbnails job, thumbnail_next_at).
    private const string ReadySql = "UPDATE files.files SET status = 'ready', ready_at = $2, thumbnail_next_at = CASE WHEN kind = 'image' THEN $2 END WHERE id = $1 AND status = 'scanning' RETURNING org_id, uploader_account_id, kind";

    private const string ReadyKeptSql = "SELECT id FROM files.files WHERE id = ANY($1) AND status IN ('ready', 'attached')";

    // Rejections of a batch are applied together (RejectAsync): the files are locked first, in id order, then the counters of the organizations they belong to
    // in org_id order, then each counter is updated once (QuotaCounters). A rejected file leaves the used bytes; the update finds a scanning file once, however
    // often the outcome is applied.
    private const string RejectClaimSql = "SELECT id, org_id, uploader_account_id, size FROM files.files WHERE id = ANY($1) AND status = 'scanning' ORDER BY id FOR UPDATE";

    // The object was deleted before this update. A late PUT through the upload URL (valid 15 minutes, a slow transfer outlives it) could bring it back, so a file rejected within 24 hours
    // of its creation is deleted a second time then (final_purge_at; the purge job records that one as object_deleted_at, flow 6, step 6). $2: now.
    private const string RejectSql = """
        UPDATE files.files
        SET status = 'rejected',
            final_purge_at = CASE WHEN $2 < created_at + interval '24 hours' THEN created_at + interval '24 hours' END,
            first_purged_at = CASE WHEN $2 < created_at + interval '24 hours' THEN $2 END
        WHERE id = ANY($1)
        """;

    private const string RejectedSql = "SELECT id FROM files.files WHERE id = ANY($1) AND status = 'rejected'";

    private const string RefundSql = "UPDATE files.files SET scan_attempts = GREATEST(scan_attempts - 1, 0), scan_next_at = $2 WHERE id = $1 AND status = 'scanning'";

    // $1: the bound, $2: now.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(created_at)
        FROM (SELECT created_at FROM files.files WHERE status = 'scanning' AND scan_next_at <= $2 ORDER BY scan_next_at LIMIT $1) due
        """;

    private readonly IFileStorageProvider _storageProvider;
    private readonly IFileScanner _scanner;
    private readonly ILiveEventPublisher _live;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<FileScanJob> _logger;
    private readonly SemaphoreSlim _slots = new(Concurrency, Concurrency);
    private readonly ConcurrentQueue<Outcome> _outcomes = new();
    private readonly ConcurrentQueue<FileRejectedPayload> _staged = new();
    private readonly ConcurrentQueue<FileReadyPayload> _stagedReady = new();
    private readonly List<FileRejectedPayload> _commitRejected = [];
    private readonly List<FileReadyPayload> _commitReady = [];
    private int _publishing;
    private readonly CancellationTokenSource _stop = new();
    private int _inFlight;
    private long _pausedUntilTicks;

    public FileScanJob(IFileStorageProvider storageProvider, IFileScanner scanner, ILiveEventPublisher live, TimeProvider timeProvider, ILogger<FileScanJob> logger)
    {
        _storageProvider = storageProvider;
        _scanner = scanner;
        _live = live;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private enum OutcomeKind
    {
        /// <summary>No change: the claim's backoff decides when the file is tried again.</summary>
        Failed,
        Ready,
        Rejected,

        /// <summary>The scanner could not be reached: the attempt is given back.</summary>
        Outage,
    }

    /// <summary>Scans running or finished but not yet applied (for tests that run the job until it is idle).</summary>
    /// <summary>Finished scans waiting to be applied (for tests).</summary>
    internal int OutcomesReady => _outcomes.Count;

    internal int PendingWork => Volatile.Read(ref _inFlight) + _outcomes.Count + _staged.Count + _stagedReady.Count + _commitRejected.Count + _commitReady.Count + Volatile.Read(ref _publishing);

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromSeconds(10);

    public int BatchSize => ClaimLimit;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        // Notices an earlier after-commit step could not send (its check failed): tried again here.
        await DrainAsync(connection, transaction, cancellationToken);

        _commitRejected.Clear();
        _commitReady.Clear();
        var now = _timeProvider.GetUtcNow();
        var applied = new List<Outcome>();
        var rejected = new List<FileRejectedPayload>();
        var ready = new List<FileReadyPayload>();
        while (applied.Count < 64 && _outcomes.TryDequeue(out var outcome))
        {
            applied.Add(outcome);
        }

        try
        {
            foreach (var outcome in applied.Where(outcome => outcome.Kind != OutcomeKind.Rejected))
            {
                await ApplyAsync(connection, transaction, outcome, now, rejected, ready, cancellationToken);
            }

            await RejectAsync(connection, transaction, applied.Where(outcome => outcome.Kind == OutcomeKind.Rejected).ToList(), rejected, now, cancellationToken);
        }
        catch
        {
            // The runner rolls back; the outcomes are applied again at the next run (the updates are conditional).
            foreach (var outcome in applied)
            {
                _outcomes.Enqueue(outcome);
            }

            throw;
        }

        // Sent by the after-commit step, once the runner committed this batch (a rollback sends nothing).
        _commitRejected.AddRange(rejected);
        _commitReady.AddRange(ready);

        var claims = new List<Claim>();
        var capacity = ClaimLimit - Volatile.Read(ref _inFlight);
        if (capacity > 0 && now.UtcTicks >= Interlocked.Read(ref _pausedUntilTicks))
        {
            await using var command = new NpgsqlCommand(ClaimSql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = capacity });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claims.Add(new Claim(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt32(4)));
            }
        }

        foreach (var claim in claims)
        {
            Interlocked.Increment(ref _inFlight);
            _ = Task.Run(() => ScanInBackgroundAsync(claim), CancellationToken.None);
        }

        return Math.Min(applied.Count + claims.Count, BatchSize);
    }

    /// <summary>Right after the runner committed a batch: the notices it produced go out at once, not with the next run. Notices whose check fails stay queued for the next run.</summary>
    public async Task AfterCommitAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        foreach (var notice in _commitRejected)
        {
            _staged.Enqueue(notice);
        }

        foreach (var notice in _commitReady)
        {
            _stagedReady.Enqueue(notice);
        }

        _commitRejected.Clear();
        _commitReady.Clear();
        await DrainAsync(connection, null, cancellationToken);
    }

    // Keeps only the notices whose file the database still shows as rejected, ready or attached, and sends them from the background (a slow backplane must
    // not hold a transaction or a pooled connection). When the check fails the notices go back to their queues.
    private async Task DrainAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var staged = new List<FileRejectedPayload>();
        while (staged.Count < 64 && _staged.TryDequeue(out var notice))
        {
            staged.Add(notice);
        }

        var stagedReady = new List<FileReadyPayload>();
        while (stagedReady.Count < 64 && _stagedReady.TryDequeue(out var readyNotice))
        {
            stagedReady.Add(readyNotice);
        }

        List<FileRejectedPayload> due = staged;
        List<FileReadyPayload> dueReady = stagedReady;
        try
        {
            if (staged.Count > 0)
            {
                due = await KeepRejectedAsync(connection, transaction, staged, cancellationToken);
            }

            if (stagedReady.Count > 0)
            {
                dueReady = await KeepReadyAsync(connection, transaction, stagedReady, cancellationToken);
            }
        }
        catch
        {
            foreach (var notice in staged)
            {
                _staged.Enqueue(notice);
            }

            foreach (var notice in stagedReady)
            {
                _stagedReady.Enqueue(notice);
            }

            throw;
        }

        if (due.Count > 0)
        {
            Interlocked.Increment(ref _publishing);
            _ = Task.Run(() => PublishAsync(due), CancellationToken.None);
        }

        if (dueReady.Count > 0)
        {
            Interlocked.Increment(ref _publishing);
            _ = Task.Run(() => PublishReadyAsync(dueReady), CancellationToken.None);
        }
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = _timeProvider.GetUtcNow() });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1);
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
        _slots.Dispose();
    }

    // Only the files the database says are rejected: a transaction that rolled back after staging leaves a scanning file.
    private static async Task<List<FileRejectedPayload>> KeepRejectedAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, List<FileRejectedPayload> staged, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RejectedSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. staged.Select(notice => notice.FileId)] });
        var rejected = new HashSet<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rejected.Add(reader.GetGuid(0));
            }
        }

        return [.. staged.Where(notice => rejected.Contains(notice.FileId))];
    }

    // Only the files the database says are ready (or attached since): a transaction that rolled back after staging leaves a scanning file.
    private static async Task<List<FileReadyPayload>> KeepReadyAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, List<FileReadyPayload> staged, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReadyKeptSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. staged.Select(notice => notice.FileId)] });
        var kept = new HashSet<Guid>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                kept.Add(reader.GetGuid(0));
            }
        }

        return [.. staged.Where(notice => kept.Contains(notice.FileId))];
    }

    private async Task PublishReadyAsync(List<FileReadyPayload> notices)
    {
        try
        {
            foreach (var notice in notices)
            {
                await _live.PublishAsync(notice, _stop.Token);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNoticeFailed(_logger, exception.GetType().Name);
        }
        finally
        {
            Interlocked.Decrement(ref _publishing);
        }
    }

    private async Task PublishAsync(List<FileRejectedPayload> notices)
    {
        try
        {
            foreach (var notice in notices)
            {
                await _live.PublishAsync(notice, _stop.Token);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogNoticeFailed(_logger, exception.GetType().Name);
        }
        finally
        {
            Interlocked.Decrement(ref _publishing);
        }
    }

    private async Task RejectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, List<Outcome> outcomes, List<FileRejectedPayload> rejected, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (outcomes.Count == 0)
        {
            return;
        }

        var reasons = outcomes.GroupBy(outcome => outcome.Id).ToDictionary(group => group.Key, group => group.First().Reason);
        var locked = new List<(Guid Id, Guid OrgId, Guid Uploader, long Size)>();
        await using (var claim = new NpgsqlCommand(RejectClaimSql, connection, transaction))
        {
            claim.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. reasons.Keys] });
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                locked.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt64(3)));
            }
        }

        if (locked.Count == 0)
        {
            return;
        }

        await using (var reject = new NpgsqlCommand(RejectSql, connection, transaction))
        {
            reject.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. locked.Select(file => file.Id)] });
            reject.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await reject.ExecuteNonQueryAsync(cancellationToken);
        }

        await QuotaCounters.ApplyAsync(connection, transaction, locked.Select(file => new QuotaDelta(file.OrgId, -file.Size, 0)), JobName, _logger, cancellationToken);
        foreach (var file in locked)
        {
            rejected.Add(new FileRejectedPayload(file.OrgId, file.Uploader, file.Id, reasons[file.Id] ?? FileRejectedPayload.ScanFailed));
        }
    }

    private static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Outcome outcome, DateTimeOffset now, List<FileRejectedPayload> rejected, List<FileReadyPayload> ready, CancellationToken cancellationToken)
    {
        switch (outcome.Kind)
        {
            case OutcomeKind.Ready:
                await using (var command = new NpgsqlCommand(ReadySql, connection, transaction))
                {
                    command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
                    command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        ready.Add(new FileReadyPayload(reader.GetGuid(0), reader.GetGuid(1), outcome.Id, FileReadyPayload.Ready, reader.GetString(2)));
                    }
                }

                break;
            case OutcomeKind.Outage:
                await using (var command = new NpgsqlCommand(RefundSql, connection, transaction))
                {
                    command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
                    command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now + OutagePause });
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }

                break;
            default:
                break;
        }
    }

    private async Task ScanInBackgroundAsync(Claim claim)
    {
        Outcome outcome;
        try
        {
            await _slots.WaitAsync(_stop.Token);
            try
            {
                outcome = await ScanAsync(claim, _stop.Token);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            Interlocked.Decrement(ref _inFlight);
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LogFailed(_logger, claim.Id, claim.OrganizationId, exception.GetType().Name);
            outcome = new Outcome(claim.Id, OutcomeKind.Failed);
        }

        _outcomes.Enqueue(outcome);
        Interlocked.Decrement(ref _inFlight);
    }

    private async Task<Outcome> ScanAsync(Claim claim, CancellationToken cancellationToken)
    {
        var storage = _storageProvider.ForOrganization(claim.OrganizationId);
        if (claim.Attempt > MaxAttempts)
        {
            // Never answered in the allowed attempts: nothing is served from it.
            await storage.DeleteAsync(claim.StorageKey, cancellationToken);
            LogGaveUp(_logger, claim.Id, claim.OrganizationId, MaxAttempts);
            return new Outcome(claim.Id, OutcomeKind.Rejected, FileRejectedPayload.ScanFailed);
        }

        ScanVerdict verdict;
        try
        {
            verdict = await storage.ReadAsync(claim.StorageKey, stream => _scanner.ScanAsync(stream, claim.Size, cancellationToken), cancellationToken);
        }
        catch (FileNotFoundException)
        {
            // Nothing to scan and nothing to serve: the file can never be used.
            LogMissing(_logger, claim.Id, claim.OrganizationId);
            return new Outcome(claim.Id, OutcomeKind.Rejected, FileRejectedPayload.ScanFailed);
        }
        catch (ScannerUnavailableException exception)
        {
            LogUnavailable(_logger, claim.Id, claim.OrganizationId, exception.IsOutage);
            if (exception.IsOutage)
            {
                Interlocked.Exchange(ref _pausedUntilTicks, (_timeProvider.GetUtcNow() + OutagePause).UtcTicks);
                return new Outcome(claim.Id, OutcomeKind.Outage);
            }

            return new Outcome(claim.Id, OutcomeKind.Failed);
        }

        if (verdict == ScanVerdict.Clean)
        {
            LogClean(_logger, claim.Id, claim.OrganizationId);
            return new Outcome(claim.Id, OutcomeKind.Ready);
        }

        // The object goes first: if this fails the file stays scanning and is tried again.
        await storage.DeleteAsync(claim.StorageKey, cancellationToken);
        LogRejected(_logger, claim.Id, claim.OrganizationId);
        return new Outcome(claim.Id, OutcomeKind.Rejected, FileRejectedPayload.Malware);
    }

    private sealed record Claim(Guid Id, Guid OrganizationId, string StorageKey, long Size, int Attempt);

    private sealed record Outcome(Guid Id, OutcomeKind Kind, string? Reason = null);

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "File {FileId} in organization {OrganizationId} passed the malware scan.")]
    private static partial void LogClean(ILogger logger, Guid fileId, Guid organizationId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "File {FileId} in organization {OrganizationId} was rejected by the malware scan; its object was deleted.")]
    private static partial void LogRejected(ILogger logger, Guid fileId, Guid organizationId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "The scanner gave no answer for file {FileId} in organization {OrganizationId} (unreachable: {Outage}); it stays unscanned and unserved.")]
    private static partial void LogUnavailable(ILogger logger, Guid fileId, Guid organizationId, bool outage);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "The object of scanning file {FileId} in organization {OrganizationId} is missing; the file is rejected.")]
    private static partial void LogMissing(ILogger logger, Guid fileId, Guid organizationId);

    [LoggerMessage(EventId = 5, Level = LogLevel.Error, Message = "File {FileId} in organization {OrganizationId} got no scan answer in {MaxAttempts} attempts; it is rejected and its object deleted.")]
    private static partial void LogGaveUp(ILogger logger, Guid fileId, Guid organizationId, int maxAttempts);

    [LoggerMessage(EventId = 7, Level = LogLevel.Warning, Message = "Telling uploaders about rejected files failed ({ExceptionType}); the files stay rejected.")]
    private static partial void LogNoticeFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning, Message = "Scanning file {FileId} in organization {OrganizationId} failed ({ExceptionType}); it is tried again after its backoff.")]
    private static partial void LogFailed(ILogger logger, Guid fileId, Guid organizationId, string exceptionType);
}
