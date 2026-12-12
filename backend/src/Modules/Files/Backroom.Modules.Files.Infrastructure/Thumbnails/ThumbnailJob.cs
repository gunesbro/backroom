using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;

namespace Backroom.Modules.Files.Infrastructure.Thumbnails;

/// <summary>
/// Makes the thumbnails of ready images (docs/contracts/phase-2.md, flow 6, step 3 and "Server details (step 25, thumbnails)"; docs/adr/0010). The scan job sets <c>thumbnail_next_at</c> when a clean image becomes
/// <c>ready</c>; this job claims the due ones (<c>files_thumbnail_due_idx</c>, <c>FOR UPDATE SKIP LOCKED</c>) and, like the scan job, holds no database connection while it works: the claim
/// moves <c>thumbnail_next_at</c> ahead by a backoff (2 minutes, doubling) and counts the attempt (the third claim clears it, so a file is tried three times at most). The work starts only after the
/// claim's transaction committed (<see cref="IMaintenanceAfterCommit"/>), so a crash of the process in a decode cannot roll the claim back and repeat for ever.
/// <para>
/// The work of one file runs in the background, with no transaction and no row lock, and ends within <see cref="WorkTimeout"/>: it reads the object from storage (at most
/// <see cref="IThumbnailGenerator.MaxSourceBytes"/>), decodes and re-encodes it (at most <see cref="Concurrency"/> at a time, and together within <see cref="MemoryBudgetBytes"/>: one
/// <see cref="MemoryBudget"/> lease covers the source buffer and the decode from the read to the end of the encode), writes the two objects, and queues an outcome. A decode is native code that
/// cannot be cancelled: the time limit stops the waiting, the read and the writes, not a decode that has started (its size is bounded by the header checks instead).
/// </para>
/// <para>
/// A later run applies the outcomes in one short transaction: it locks the files' rows in id order with <c>SKIP LOCKED</c> (it never waits for a delete or an attach, so there is no deadlock and
/// no storage call under a lock), checks that each file is still <c>ready</c> or <c>attached</c> and only then inserts the rows and clears the queue. A file that left meanwhile has its two
/// objects deleted after the commit; if that fails, or the process dies between the write and the commit, the second purge of the file removes them: a file that leaves while its thumbnails may be
/// written (a ready image without thumbnail rows) gets <c>final_purge_at</c> an hour after it left, which is later than <see cref="WorkTimeout"/> plus the grace of the first purge. The keys depend only
/// on the file (<see cref="ThumbnailSizes.Key"/>), so a repeated write overwrites. Images that cannot have thumbnails (damaged, over 50 megapixels, too tall, not decodable) are final: the file stays
/// usable, <c>thumbnail_next_at</c> is cleared and nothing is retried. A failed read is retried by the claim's backoff and uses an attempt; a failed write is a storage problem, not the image's: it gives
/// the attempt back (for a file younger than a day, so the retries stay bounded). One failing file never affects the others. A failure never touches the file's status. The role reads no name, type or
/// account. Logs and spans carry ids, sizes and result codes only.
/// </para>
/// </summary>
internal sealed partial class ThumbnailJob : IMaintenanceJob, IMaintenanceBacklog, IMaintenanceAfterCommit, IDisposable
{
    public const string JobName = "files.thumbnails";

    /// <summary>Images decoded at once.</summary>
    public const int Concurrency = 2;

    /// <summary>Attempts a file gets (claims) before it is left without thumbnails.</summary>
    public const int MaxAttempts = 3;

    /// <summary>What the decodes that run together may hold: the source buffers and the estimate of the decode (<see cref="ThumbnailInspection.DecodeBytes"/>). One request over it runs alone.</summary>
    public const long MemoryBudgetBytes = 320L * 1024 * 1024;

    /// <summary>The most one file's whole background work may take, from its claim to its last write.</summary>
    public static readonly TimeSpan WorkTimeout = TimeSpan.FromMinutes(10);

    /// <summary>The most a read of the source may take.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The most one write of a thumbnail may take.</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(20);

    /// <summary>A write that fails gives the attempt back only for files younger than this.</summary>
    public static readonly TimeSpan RefundWindow = TimeSpan.FromDays(1);

    private const int ClaimLimit = 4;

    private const int ApplyLimit = 8;

    /// <summary>How often an outcome is applied again (after a failed run or a locked row) before it is dropped; the claim's backoff makes the file come back later.</summary>
    private const int MaxApplies = 5;

    /// <summary>The first bytes of an object that are read to inspect the header before the room for the whole decode is reserved.</summary>
    private const int PrefixBytes = 256 * 1024;

    // $1: now, $2: limit, $3: attempts allowed. The backoff is 2 minutes doubled for every earlier attempt; the last allowed claim clears the time.
    internal const string ClaimSql = """
        WITH due AS MATERIALIZED (
            SELECT id FROM files.files
            WHERE thumbnail_next_at <= $1 AND status IN ('ready', 'attached')
            ORDER BY thumbnail_next_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE files.files f
        SET thumbnail_attempts = f.thumbnail_attempts + 1,
            thumbnail_next_at = CASE WHEN f.thumbnail_attempts + 1 >= $3 THEN NULL ELSE $1 + make_interval(secs => 120 * power(2, f.thumbnail_attempts)) END
        FROM due
        WHERE f.id = due.id
        RETURNING f.id, f.org_id, f.storage_key, f.size, f.thumbnail_attempts
        """;

    // In id order, never waiting: a row that someone else holds is applied in a later run.
    private const string LockSql = "SELECT id, status FROM files.files WHERE id = ANY($1) ORDER BY id FOR UPDATE SKIP LOCKED";

    private const string InsertSql = """
        INSERT INTO files.thumbnails (org_id, file_id, width_key, storage_key, width, height)
        VALUES ($1, $2, $3, $4, $5, $6)
        ON CONFLICT DO NOTHING
        """;

    private const string DoneSql = "UPDATE files.files SET thumbnail_next_at = NULL WHERE id = $1";

    // $1: the file, $2: now, $3: the oldest ready_at that still gets a refund.
    private const string RefundSql = """
        UPDATE files.files
        SET thumbnail_attempts = greatest(thumbnail_attempts - 1, 0), thumbnail_next_at = $2 + interval '2 minutes'
        WHERE id = $1 AND ready_at > $3
        """;

    // $1: the bound, $2: now. Claimed files have their time moved ahead, so this is the files nobody works on yet.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(due_at)
        FROM (SELECT thumbnail_next_at AS due_at FROM files.files WHERE thumbnail_next_at <= $2 AND status IN ('ready', 'attached') ORDER BY thumbnail_next_at LIMIT $1) due
        """;

    private readonly IFileStorageProvider _storageProvider;
    private readonly IThumbnailGenerator _generator;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ThumbnailJob> _logger;
    private readonly MemoryBudget _budget = new(MemoryBudgetBytes);
    private readonly SemaphoreSlim _slots = new(Concurrency, Concurrency);
    private readonly ConcurrentQueue<Outcome> _outcomes = new();
    private readonly CancellationTokenSource _stop = new();

    // State of the run in progress. The runner runs one batch at a time; a batch that did not commit leaves these behind and the next one starts by undoing them.
    private readonly List<Outcome> _applying = [];
    private readonly List<Outcome> _skipped = [];
    private readonly List<Claim> _starting = [];
    private readonly List<(Guid OrganizationId, string StorageKey)> _orphans = [];
    private int _inFlight;

    public ThumbnailJob(IFileStorageProvider storageProvider, IThumbnailGenerator generator, TimeProvider timeProvider, ILogger<ThumbnailJob> logger)
    {
        _storageProvider = storageProvider;
        _generator = generator;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    private enum OutcomeKind
    {
        /// <summary>The thumbnails are written; their rows are to be inserted.</summary>
        Stored,

        /// <summary>The image cannot have thumbnails, whatever is tried: the file is left without.</summary>
        Final,

        /// <summary>Storage refused a write: the attempt is given back.</summary>
        StorageFailed,
    }

    /// <summary>Claims being worked on or finished and not yet applied (for tests that run the job until it is idle).</summary>
    internal int PendingWork => Volatile.Read(ref _inFlight) + _outcomes.Count + _starting.Count + _applying.Count + _skipped.Count;

    /// <summary>Finished work waiting to be applied (for tests).</summary>
    internal int OutcomesReady => _outcomes.Count;

    /// <summary>Bytes of the budget in use now (for tests).</summary>
    internal long BudgetInUse => _budget.Used;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromSeconds(10);

    public int BatchSize => ClaimLimit;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        UndoUncommittedBatch();
        while (_applying.Count < ApplyLimit && _outcomes.TryDequeue(out var outcome))
        {
            _applying.Add(outcome);
        }

        if (_applying.Count > 0)
        {
            await ApplyAsync(connection, transaction, cancellationToken);
        }

        var now = _timeProvider.GetUtcNow();
        var capacity = ClaimLimit - Volatile.Read(ref _inFlight) - _outcomes.Count;
        if (capacity > 0)
        {
            await using var command = new NpgsqlCommand(ClaimSql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = capacity });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaxAttempts });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                _starting.Add(new Claim(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt16(4)));
            }
        }

        return Math.Min(_applying.Count + _starting.Count, BatchSize);
    }

    /// <summary>The batch's transaction committed: its claims start working, its skipped outcomes are queued again and the objects of files that left are deleted.</summary>
    public async Task AfterCommitAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        _applying.Clear();
        foreach (var outcome in _skipped)
        {
            Requeue(outcome);
        }

        _skipped.Clear();
        var orphans = _orphans.ToArray();
        _orphans.Clear();
        foreach (var claim in _starting)
        {
            Interlocked.Increment(ref _inFlight);
            _ = Task.Run(() => WorkInBackgroundAsync(claim), CancellationToken.None);
        }

        _starting.Clear();
        foreach (var (organizationId, key) in orphans)
        {
            await DeleteOrphanAsync(organizationId, key, cancellationToken);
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

    // The previous batch did not commit (its AfterCommit did not run): its claims were rolled back with it, and its outcomes were not applied.
    private void UndoUncommittedBatch()
    {
        foreach (var outcome in _applying)
        {
            Requeue(outcome);
        }

        _applying.Clear();
        _skipped.Clear();
        _starting.Clear();
        _orphans.Clear();
    }

    private void Requeue(Outcome outcome)
    {
        if (outcome.Applies + 1 < MaxApplies)
        {
            _outcomes.Enqueue(outcome with { Applies = outcome.Applies + 1 });
        }
    }

    private async Task WorkInBackgroundAsync(Claim claim)
    {
        try
        {
            using var overall = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            overall.CancelAfter(WorkTimeout);
            Outcome? outcome;
            await _slots.WaitAsync(overall.Token);
            try
            {
                outcome = await MakeAsync(claim, overall.Token);
            }
            finally
            {
                _slots.Release();
            }

            if (outcome is not null)
            {
                _outcomes.Enqueue(outcome);
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped, or out of time: nothing is queued, the claim's backoff brings the file back.
            LogFailed(_logger, claim.Id, claim.OrganizationId, nameof(OperationCanceledException));
        }
#pragma warning disable CA1031 // Whatever goes wrong with one image (storage, the decoder) must not stop the others; the claim's backoff retries it.
        catch (Exception exception) when (exception is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            LogFailed(_logger, claim.Id, claim.OrganizationId, exception.GetType().Name);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    // The outcome to apply, or null when nothing has to change (the claim's backoff retries the file).
    private async Task<Outcome?> MakeAsync(Claim claim, CancellationToken cancellationToken)
    {
        using var activity = FilesTelemetry.Source.StartActivity("files.thumbnail");
        activity?.SetTag("files.file_id", claim.Id);
        activity?.SetTag("files.org_id", claim.OrganizationId);
        activity?.SetTag("files.size", claim.Size);
        activity?.SetTag("files.attempt", claim.Attempt);

        if (claim.Size > IThumbnailGenerator.MaxSourceBytes)
        {
            // Decided from the recorded size: the object is never read.
            return Final(claim, activity, ThumbnailFailure.TooLarge);
        }

        // 1. The header decides what the decode needs. The first bytes are enough for it; when they are not (a damaged or unusual header) the whole decode budget is reserved.
        var size = (int)claim.Size;
        var rented = PoolSize(size);
        long decodeBytes;
        var prefixSize = Math.Min(size, PrefixBytes);
        var prefix = ArrayPool<byte>.Shared.Rent(prefixSize);
        try
        {
            await ReadAsync(claim, prefix, prefixSize, cancellationToken);
            var header = _generator.Inspect(prefix.AsMemory(0, prefixSize));
            if (header.Failure is { } headerFailure && (headerFailure != ThumbnailFailure.Corrupt || size <= prefixSize))
            {
                activity?.SetTag("files.pixels", header.Width * header.Height);
                return Final(claim, activity, headerFailure);
            }

            decodeBytes = header.Failure is null ? header.DecodeBytes : IThumbnailGenerator.MaxDecodeBytes;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(prefix);
        }

        // 2. One lease from the read to the end of the encode: the real size of the rented buffer and the decode.
        using var lease = await _budget.AcquireAsync(rented + decodeBytes, cancellationToken);
        var source = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            await ReadAsync(claim, source, size, cancellationToken);
            var memory = source.AsMemory(0, size);
            var inspection = _generator.Inspect(memory);
            activity?.SetTag("files.pixels", inspection.Width * inspection.Height);
            if (inspection.Failure is { } failure)
            {
                return Final(claim, activity, failure);
            }

            if (inspection.DecodeBytes > decodeBytes)
            {
                // The whole object needs more than its header said (it is not the file whose header was read): nothing was reserved for it.
                return Final(claim, activity, ThumbnailFailure.TooLarge);
            }

            var result = await Task.Run(() => _generator.Generate(memory), cancellationToken);
            if (result.Thumbnails is not { } thumbnails)
            {
                return Final(claim, activity, result.Failure ?? ThumbnailFailure.Corrupt);
            }

            lease.Dispose();
            return await StoreAsync(claim, thumbnails, activity, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(source);
        }
    }

    // Writes the objects; no lock is held and no transaction is open. A failed write is reported, never thrown, so the batch of the other files goes on.
    private async Task<Outcome?> StoreAsync(Claim claim, IReadOnlyList<GeneratedThumbnail> thumbnails, Activity? activity, CancellationToken cancellationToken)
    {
        var storage = _storageProvider.ForOrganization(claim.OrganizationId);
        try
        {
            foreach (var thumbnail in thumbnails)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(WriteTimeout);
                await storage.PutAsync(ThumbnailSizes.Key(claim.StorageKey, thumbnail.WidthKey), thumbnail.Content, "image/webp", timeout.Token);
            }
        }
#pragma warning disable CA1031 // Storage may fail in any way; the attempt is given back and the file is tried again.
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            activity?.SetTag("files.thumbnail_result", "storage-failed");
            LogFailed(_logger, claim.Id, claim.OrganizationId, exception.GetType().Name);
            return new Outcome(claim.Id, claim.OrganizationId, claim.StorageKey, OutcomeKind.StorageFailed, null);
        }

        activity?.SetTag("files.thumbnail_result", "made");
        LogMade(_logger, claim.Id, claim.OrganizationId, thumbnails.Count);
        return new Outcome(claim.Id, claim.OrganizationId, claim.StorageKey, OutcomeKind.Stored, [.. thumbnails.Select(thumbnail => new StoredThumbnail(thumbnail.WidthKey, thumbnail.Width, thumbnail.Height))]);
    }

    // The rented size of an array of the shared pool: the next power of two (at least 16).
    private static long PoolSize(int size) => size <= 16 ? 16 : (long)BitOperations.RoundUpToPowerOf2((uint)size);

    private async Task ReadAsync(Claim claim, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        var whole = count == (int)claim.Size;
        await _storageProvider.ForOrganization(claim.OrganizationId).ReadAsync(
            claim.StorageKey,
            async stream =>
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, count), timeout.Token);
                // An object longer than the recorded size is not the file that was scanned.
                if (whole && await stream.ReadAsync(buffer.AsMemory(0, 1), timeout.Token) != 0)
                {
                    throw new InvalidDataException("The stored object is larger than recorded.");
                }

                return count;
            },
            timeout.Token);
    }

    private Outcome Final(Claim claim, Activity? activity, ThumbnailFailure failure)
    {
        activity?.SetTag("files.thumbnail_result", failure.ToString());
        LogFinal(_logger, claim.Id, claim.OrganizationId, failure);
        return new Outcome(claim.Id, claim.OrganizationId, claim.StorageKey, OutcomeKind.Final, null);
    }

    private async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        using var activity = FilesTelemetry.Source.StartActivity("files.thumbnail.apply");
        activity?.SetTag("files.count", _applying.Count);

        // The rows of the files are locked in id order and never waited for: a delete or an attach that holds one is not delayed, and nothing here can deadlock with it.
        var status = new Dictionary<Guid, string>();
        await using (var lockCommand = new NpgsqlCommand(LockSql, connection, transaction))
        {
            lockCommand.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. _applying.Select(outcome => outcome.Id).Distinct()] });
            await using var reader = await lockCommand.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                status[reader.GetGuid(0)] = reader.GetString(1);
            }
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var outcome in _applying.OrderBy(outcome => outcome.Id))
        {
            if (!status.TryGetValue(outcome.Id, out var current))
            {
                // Locked by someone else right now: applied in a later run.
                _skipped.Add(outcome);
                continue;
            }

            if (current is not ("ready" or "attached"))
            {
                // The file left while its thumbnails were made: nothing is recorded, the objects that were written go once this commits.
                LogDropped(_logger, outcome.Id, outcome.OrganizationId);
                if (outcome.Kind == OutcomeKind.Stored)
                {
                    foreach (var width in ThumbnailSizes.All)
                    {
                        _orphans.Add((outcome.OrganizationId, ThumbnailSizes.Key(outcome.StorageKey, width)));
                    }
                }

                continue;
            }

            if (outcome.Kind == OutcomeKind.StorageFailed)
            {
                await using var refund = new NpgsqlCommand(RefundSql, connection, transaction);
                refund.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
                refund.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
                refund.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - RefundWindow });
                await refund.ExecuteNonQueryAsync(cancellationToken);
                continue;
            }

            foreach (var thumbnail in outcome.Thumbnails ?? [])
            {
                await using var insert = new NpgsqlCommand(InsertSql, connection, transaction);
                insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.OrganizationId });
                insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
                insert.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)thumbnail.WidthKey });
                insert.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ThumbnailSizes.Key(outcome.StorageKey, thumbnail.WidthKey) });
                insert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = thumbnail.Width });
                insert.Parameters.Add(new NpgsqlParameter<int> { TypedValue = thumbnail.Height });
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var done = new NpgsqlCommand(DoneSql, connection, transaction);
            done.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
            await done.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private async Task DeleteOrphanAsync(Guid organizationId, string key, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(WriteTimeout);
            await _storageProvider.ForOrganization(organizationId).DeleteAsync(key, timeout.Token);
        }
#pragma warning disable CA1031 // The second purge of the file removes what this could not.
        catch (Exception exception) when (exception is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            LogOrphanFailed(_logger, organizationId, exception.GetType().Name);
        }
    }

    private sealed record Claim(Guid Id, Guid OrganizationId, string StorageKey, long Size, int Attempt);

    private sealed record StoredThumbnail(int WidthKey, int Width, int Height);

    private sealed record Outcome(Guid Id, Guid OrganizationId, string StorageKey, OutcomeKind Kind, IReadOnlyList<StoredThumbnail>? Thumbnails, int Applies = 0);

    [LoggerMessage(Level = LogLevel.Information, Message = "Made {Count} thumbnails of file {FileId} in organization {OrganizationId}.")]
    private static partial void LogMade(ILogger logger, Guid fileId, Guid organizationId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "File {FileId} in organization {OrganizationId} gets no thumbnails: {Reason}.")]
    private static partial void LogFinal(ILogger logger, Guid fileId, Guid organizationId, ThumbnailFailure reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Thumbnails of file {FileId} in organization {OrganizationId} were dropped: the file is no longer ready.")]
    private static partial void LogDropped(ILogger logger, Guid fileId, Guid organizationId);

    // The exception type only: its message could carry a key or a path.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Making the thumbnails of file {FileId} in organization {OrganizationId} failed ({ExceptionType}); it is tried again later.")]
    private static partial void LogFailed(ILogger logger, Guid fileId, Guid organizationId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A thumbnail object of a deleted file in organization {OrganizationId} could not be deleted ({ExceptionType}); the second purge removes it.")]
    private static partial void LogOrphanFailed(ILogger logger, Guid organizationId, string exceptionType);
}
