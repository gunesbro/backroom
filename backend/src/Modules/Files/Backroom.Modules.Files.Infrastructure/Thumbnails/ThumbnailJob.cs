using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;

namespace Backroom.Modules.Files.Infrastructure.Thumbnails;

/// <summary>
/// Makes the thumbnails of ready images (docs/contracts/phase-2.md, flow 6, step 3 and "Server details (step 25, thumbnails)"; docs/adr/0010). The scan job sets <c>thumbnail_next_at</c> when a clean image becomes
/// <c>ready</c>; this job claims the due ones (<c>files_thumbnail_due_idx</c>, <c>FOR UPDATE SKIP LOCKED</c>) and, like the scan job, holds no database connection while it works: the claim
/// moves <c>thumbnail_next_at</c> ahead by a backoff (2 minutes, doubling) and counts the attempt (the third claim clears it, so a file is tried three times at most), the images are read
/// from storage (at most <see cref="IThumbnailGenerator.MaxSourceBytes"/>), decoded and re-encoded in the background (at most <see cref="Concurrency"/> at a time, and together within
/// <see cref="MemoryBudgetBytes"/> of decoded pixels, <see cref="MemoryBudget"/>), and each outcome is applied by a later run in the runner's transaction.
/// <para>
/// Applying a finished set of thumbnails is the step that cannot race with a delete: the job locks the file's row (<c>FOR UPDATE</c>; a delete, an expiry and the scan job's updates take the
/// same lock), checks that the file is still <c>ready</c> or <c>attached</c>, and only then writes the two objects and their rows, in that transaction. A file deleted meanwhile finds nothing
/// written (the bytes are dropped); a delete that comes after finds the rows and the objects, and the purge removes both. A crash between the write and the commit leaves objects under keys
/// that depend only on the file (<see cref="ThumbnailSizes.Key"/>), which the next try overwrites or the purge deletes with the file. Images that cannot have thumbnails (damaged, over 50 megapixels,
/// not decodable) are final: the file stays usable, <c>thumbnail_next_at</c> is cleared and nothing is retried; a failed storage read or write is retried by the backoff. A failure never touches the
/// file's status. The role reads no name, type or account. Logs and spans carry ids, sizes and result codes only.
/// </para>
/// </summary>
internal sealed partial class ThumbnailJob : IMaintenanceJob, IMaintenanceBacklog, IDisposable
{
    public const string JobName = "files.thumbnails";

    /// <summary>Images decoded at once.</summary>
    public const int Concurrency = 2;

    /// <summary>Attempts a file gets (claims) before it is left without thumbnails.</summary>
    public const int MaxAttempts = 3;

    /// <summary>What the decodes that run together may hold: the sources and the decoded pixels (a 50 megapixel PNG alone needs about 250 MiB).</summary>
    public const long MemoryBudgetBytes = 320L * 1024 * 1024;

    /// <summary>The most a read of the source may take.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The most one outcome may take to write its two small objects.</summary>
    public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(20);

    private const int ClaimLimit = 4;

    private const int ApplyLimit = 8;

    /// <summary>How often a finished outcome is applied again after a failed run before it is dropped.</summary>
    private const int MaxApplies = 3;

    // $1: now, $2: limit, $3: attempts allowed. The backoff is 2 minutes doubled for every earlier attempt; the last allowed claim clears the time.
    private const string ClaimSql = """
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

    private const string LockSql = "SELECT status FROM files.files WHERE id = $1 FOR UPDATE";

    private const string InsertSql = """
        INSERT INTO files.thumbnails (org_id, file_id, width_key, storage_key, width, height)
        VALUES ($1, $2, $3, $4, $5, $6)
        ON CONFLICT DO NOTHING
        """;

    private const string DoneSql = "UPDATE files.files SET thumbnail_next_at = NULL WHERE id = $1";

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
        /// <summary>Thumbnails to write.</summary>
        Done,

        /// <summary>The image cannot have thumbnails, whatever is tried: the file is left without.</summary>
        Final,

        /// <summary>Storage or an unexpected error: nothing changes, the claim's backoff decides when it is tried again.</summary>
        Retry,
    }

    /// <summary>Claims being worked on or finished and not yet applied (for tests that run the job until it is idle).</summary>
    internal int PendingWork => Volatile.Read(ref _inFlight) + _outcomes.Count;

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
        var applied = new List<Outcome>();
        while (applied.Count < ApplyLimit && _outcomes.TryDequeue(out var outcome))
        {
            applied.Add(outcome);
        }

        for (var index = 0; index < applied.Count; index++)
        {
            try
            {
                await ApplyAsync(connection, transaction, applied[index], cancellationToken);
            }
            catch
            {
                // The runner rolls back this run, so every outcome of it is applied again at the next run (the writes are repeatable). An outcome that failed MaxApplies times is dropped: its claim backoff makes the job try again later.
                foreach (var again in applied.Where(o => o.Applies + 1 < MaxApplies))
                {
                    _outcomes.Enqueue(again with { Applies = again.Applies + 1 });
                }

                throw;
            }
        }

        var now = _timeProvider.GetUtcNow();
        var capacity = ClaimLimit - Volatile.Read(ref _inFlight) - _outcomes.Count;
        var claims = new List<Claim>();
        if (capacity > 0)
        {
            await using var command = new NpgsqlCommand(ClaimSql, connection, transaction);
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = capacity });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaxAttempts });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claims.Add(new Claim(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt64(3), reader.GetInt16(4)));
            }
        }

        foreach (var claim in claims)
        {
            Interlocked.Increment(ref _inFlight);
            _ = Task.Run(() => WorkInBackgroundAsync(claim), CancellationToken.None);
        }

        return Math.Min(applied.Count + claims.Count, BatchSize);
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

    private async Task WorkInBackgroundAsync(Claim claim)
    {
        Outcome outcome;
        try
        {
            await _slots.WaitAsync(_stop.Token);
            try
            {
                outcome = await MakeAsync(claim, _stop.Token);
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
#pragma warning disable CA1031 // Whatever goes wrong with one image (storage, the decoder) must not stop the others; the claim's backoff retries it.
        catch (Exception exception) when (exception is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            LogFailed(_logger, claim.Id, claim.OrganizationId, exception.GetType().Name);
            outcome = new Outcome(claim.Id, claim.OrganizationId, claim.StorageKey, OutcomeKind.Retry, null);
        }

        _outcomes.Enqueue(outcome);
        Interlocked.Decrement(ref _inFlight);
    }

    private async Task<Outcome> MakeAsync(Claim claim, CancellationToken cancellationToken)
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

        var source = ArrayPool<byte>.Shared.Rent((int)claim.Size);
        try
        {
            // The source is held while it is read and while the header is checked; the decode asks for its own room before it starts.
            using (var holding = await _budget.AcquireAsync(claim.Size, cancellationToken))
            {
                await ReadAsync(claim, source, cancellationToken);
            }

            var memory = source.AsMemory(0, (int)claim.Size);
            var inspection = _generator.Inspect(memory);
            if (inspection.Failure is { } failure)
            {
                activity?.SetTag("files.pixels", inspection.Width * inspection.Height);
                return Final(claim, activity, failure);
            }

            activity?.SetTag("files.pixels", inspection.Width * inspection.Height);
            using var lease = await _budget.AcquireAsync(claim.Size + inspection.DecodeBytes, cancellationToken);
            var result = await Task.Run(() => _generator.Generate(memory), cancellationToken);
            if (result.Thumbnails is not { } thumbnails)
            {
                return Final(claim, activity, result.Failure ?? ThumbnailFailure.Corrupt);
            }

            activity?.SetTag("files.thumbnail_result", "made");
            LogMade(_logger, claim.Id, claim.OrganizationId, thumbnails.Count);
            return new Outcome(claim.Id, claim.OrganizationId, claim.StorageKey, OutcomeKind.Done, thumbnails);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(source);
        }
    }

    private async Task ReadAsync(Claim claim, byte[] buffer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReadTimeout);
        var size = (int)claim.Size;
        await _storageProvider.ForOrganization(claim.OrganizationId).ReadAsync(
            claim.StorageKey,
            async stream =>
            {
                await stream.ReadExactlyAsync(buffer.AsMemory(0, size), timeout.Token);
                // An object longer than the recorded size is not the file that was scanned.
                if (await stream.ReadAsync(buffer.AsMemory(0, 1), timeout.Token) != 0)
                {
                    throw new InvalidDataException("The stored object is larger than recorded.");
                }

                return size;
            },
            timeout.Token);
    }

    private Outcome Final(Claim claim, Activity? activity, ThumbnailFailure failure)
    {
        activity?.SetTag("files.thumbnail_result", failure.ToString());
        LogFinal(_logger, claim.Id, claim.OrganizationId, failure);
        return new Outcome(claim.Id, claim.OrganizationId, claim.StorageKey, OutcomeKind.Final, null);
    }

    private async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Outcome outcome, CancellationToken cancellationToken)
    {
        if (outcome.Kind == OutcomeKind.Retry)
        {
            return;
        }

        using var activity = FilesTelemetry.Source.StartActivity("files.thumbnail.apply");
        activity?.SetTag("files.file_id", outcome.Id);
        activity?.SetTag("files.org_id", outcome.OrganizationId);

        // The lock that makes the delete race harmless: nothing is written for a file that is no longer ready or attached, and a delete waits until this transaction ends.
        string? status;
        await using (var lockCommand = new NpgsqlCommand(LockSql, connection, transaction))
        {
            lockCommand.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
            status = await lockCommand.ExecuteScalarAsync(cancellationToken) as string;
        }

        if (status is not ("ready" or "attached"))
        {
            activity?.SetTag("files.thumbnail_result", "dropped");
            LogDropped(_logger, outcome.Id, outcome.OrganizationId);
            return;
        }

        if (outcome.Kind == OutcomeKind.Done && outcome.Thumbnails is { } thumbnails)
        {
            var storage = _storageProvider.ForOrganization(outcome.OrganizationId);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(WriteTimeout);
            foreach (var thumbnail in thumbnails)
            {
                await storage.PutAsync(ThumbnailSizes.Key(outcome.StorageKey, thumbnail.WidthKey), thumbnail.Content, "image/webp", timeout.Token);
            }

            foreach (var thumbnail in thumbnails)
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

            activity?.SetTag("files.thumbnail_result", "stored");
        }

        await using var done = new NpgsqlCommand(DoneSql, connection, transaction);
        done.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = outcome.Id });
        await done.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record Claim(Guid Id, Guid OrganizationId, string StorageKey, long Size, int Attempt);

    private sealed record Outcome(Guid Id, Guid OrganizationId, string StorageKey, OutcomeKind Kind, IReadOnlyList<GeneratedThumbnail>? Thumbnails, int Applies = 0);

    [LoggerMessage(Level = LogLevel.Information, Message = "Made {Count} thumbnails of file {FileId} in organization {OrganizationId}.")]
    private static partial void LogMade(ILogger logger, Guid fileId, Guid organizationId, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "File {FileId} in organization {OrganizationId} gets no thumbnails: {Reason}.")]
    private static partial void LogFinal(ILogger logger, Guid fileId, Guid organizationId, ThumbnailFailure reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Thumbnails of file {FileId} in organization {OrganizationId} were dropped: the file is no longer ready.")]
    private static partial void LogDropped(ILogger logger, Guid fileId, Guid organizationId);

    // The exception type only: its message could carry a key or a path.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Making the thumbnails of file {FileId} in organization {OrganizationId} failed ({ExceptionType}); it is tried again later.")]
    private static partial void LogFailed(ILogger logger, Guid fileId, Guid organizationId, string exceptionType);
}
