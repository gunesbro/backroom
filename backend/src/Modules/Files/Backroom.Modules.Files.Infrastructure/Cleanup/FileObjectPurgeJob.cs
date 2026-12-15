using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;

namespace Backroom.Modules.Files.Infrastructure.Cleanup;

/// <summary>
/// Removes the objects of deleted and expired files (docs/contracts/phase-2.md, flow 6, step 6: "Objects are deleted by a job within an hour"; docs/adr/0010).
/// A batch claims files whose object is still stored (<c>files_purge_idx</c>, <c>FOR UPDATE SKIP LOCKED</c>), deletes their objects through <see cref="IFileStorage"/>
/// (at most <see cref="Concurrency"/> at a time) and then sets <c>object_deleted_at</c> of those that succeeded, in the runner's transaction: a failed delete
/// is retried after a backoff (<c>purge_attempts</c>, <c>purge_next_at</c>), so no row says an object is gone while it is not (deleting a missing object is not an error). A file whose
/// upload URL may still be valid (<see cref="UploadUrlGrace"/> after its creation) waits for the first delete. A late <c>PUT</c> (a slow transfer that started while the URL was valid) can still finish after it, so a file that never completed (expired or deleted while pending: <c>final_purge_at</c>, 24 hours after creation)
/// gets a second delete then, and only that one sets <c>object_deleted_at</c> (<c>first_purged_at</c> records the first; <c>files_late_purge_idx</c>). The deploy phase caps the duration of an upload at the storage proxy, which bounds the transfer well inside those 24 hours. Runs every
/// <see cref="IntervalValue"/>, well inside the hour. The maintenance role reads ids, the status, the times and the storage key (never a name or type) and updates
/// <c>object_deleted_at</c>. Logs carry counts only. Thumbnails (step 25): the objects of the thumbnails of a file that was ever ready (an image with <c>ready_at</c>) are deleted with it and their rows are removed in the same transaction as the mark; a rejected file that left within 24 hours of its creation gets its second delete too.
/// </summary>
internal sealed partial class FileObjectPurgeJob(IFileStorageProvider storageProvider, TimeProvider timeProvider, ILogger<FileObjectPurgeJob> logger, int batchSize = FileObjectPurgeJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "files.object-purge";

    public const int DefaultBatchSize = 50;

    /// <summary>Objects removed at once.</summary>
    public const int Concurrency = 8;

    /// <summary>The upload URL lives 15 minutes (<c>FileService.UploadUrlLifetime</c>); the rest covers clock differences and a slow upload that started just before the URL ran out.</summary>
    public static readonly TimeSpan UploadUrlGrace = TimeSpan.FromMinutes(30);

    public static readonly TimeSpan IntervalValue = TimeSpan.FromMinutes(5);

    // $1: now, $2: created_at cutoff, $3: limit.
    private const string ClaimSql = """
        SELECT org_id, id, storage_key, (kind = 'image' AND ready_at IS NOT NULL)
        FROM files.files
        WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND first_purged_at IS NULL AND deleted_at <= $1 AND created_at <= $2 AND (purge_next_at IS NULL OR purge_next_at <= $1)
        ORDER BY deleted_at
        LIMIT $3
        FOR UPDATE SKIP LOCKED
        """;

    // The second delete of a file that never completed is due at final_purge_at (24 hours after creation, set when the file left the pending state).
    // $1: now, $2: limit.
    private const string LateClaimSql = """
        SELECT org_id, id, storage_key, (kind = 'image' AND ready_at IS NOT NULL)
        FROM files.files
        WHERE status IN ('deleted', 'expired', 'rejected') AND object_deleted_at IS NULL AND first_purged_at IS NOT NULL AND final_purge_at <= $1 AND (purge_next_at IS NULL OR purge_next_at <= $1)
        ORDER BY final_purge_at
        LIMIT $2
        FOR UPDATE SKIP LOCKED
        """;

    // After a successful delete: a file with a late purge only records the first one, every other file (and a late one after its second delete) is done.
    private const string MarkSql = """
        UPDATE files.files
        SET first_purged_at = CASE WHEN final_purge_at IS NOT NULL AND first_purged_at IS NULL THEN $2 ELSE first_purged_at END,
            object_deleted_at = CASE WHEN final_purge_at IS NULL OR first_purged_at IS NOT NULL THEN $2 END,
            purge_attempts = 0, purge_next_at = NULL
        WHERE id = ANY($1)
        """;

    private const string DeleteThumbnailsSql = "DELETE FROM files.thumbnails WHERE file_id = ANY($1)";

    // A file whose object cannot be deleted waits (5 minutes doubling per attempt, at most 6 hours) so it never heads every batch.
    private const string FailSql = """
        UPDATE files.files
        SET purge_attempts = least(purge_attempts + 1, 100),
            purge_next_at = $2 + least(interval '6 hours', interval '5 minutes' * power(2, least(purge_attempts, 7)))
        WHERE id = ANY($1)
        """;

    // $1: now, $2: created_at cutoff, $3: the bound.
    private const string BacklogSql = """
        SELECT least(count(*), $3)::integer, min(due_at)
        FROM (
            (SELECT deleted_at AS due_at FROM files.files
             WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND first_purged_at IS NULL AND deleted_at <= $1 AND created_at <= $2 AND (purge_next_at IS NULL OR purge_next_at <= $1)
             ORDER BY deleted_at LIMIT $3)
            UNION ALL
            (SELECT final_purge_at AS due_at FROM files.files
             WHERE status IN ('deleted', 'expired', 'rejected') AND object_deleted_at IS NULL AND first_purged_at IS NOT NULL AND final_purge_at <= $1 AND (purge_next_at IS NULL OR purge_next_at <= $1)
             ORDER BY final_purge_at LIMIT $3)) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => IntervalValue;

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        var claimed = new List<(Guid OrgId, Guid Id, string Key, bool Thumbnails)>();
        await using (var claim = new NpgsqlCommand(ClaimSql, connection, transaction))
        {
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - UploadUrlGrace });
            claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetBoolean(3)));
            }
        }

        if (claimed.Count < batchSize)
        {
            await using var late = new NpgsqlCommand(LateClaimSql, connection, transaction);
            late.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            late.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize - claimed.Count });
            await using var lateReader = await late.ExecuteReaderAsync(cancellationToken);
            while (await lateReader.ReadAsync(cancellationToken))
            {
                claimed.Add((lateReader.GetGuid(0), lateReader.GetGuid(1), lateReader.GetString(2), lateReader.GetBoolean(3)));
            }
        }

        if (claimed.Count == 0)
        {
            return 0;
        }

        var removed = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var failed = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        await Parallel.ForEachAsync(
            claimed,
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
            async (file, token) =>
            {
                try
                {
                    var storage = storageProvider.ForOrganization(file.OrgId);
                    // The thumbnails of a file that was ever ready go with it. Their keys come from the file's, so a thumbnail written after its row (or whose row was lost) goes too; deleting a missing object is not an error.
                    if (file.Thumbnails)
                    {
                        foreach (var width in ThumbnailSizes.All)
                        {
                            await storage.DeleteAsync(ThumbnailSizes.Key(file.Key, width), token);
                        }
                    }

                    await storage.DeleteAsync(file.Key, token);
                    removed.Add(file.Id);
                }
#pragma warning disable CA1031 // One object that cannot be deleted must not stop the others; it is retried later with a backoff.
                catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
                {
                    _ = exception;
                    failed.Add(file.Id);
                }
            });

        if (!removed.IsEmpty)
        {
            await using var mark = new NpgsqlCommand(MarkSql, connection, transaction);
            mark.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. removed] });
            mark.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await mark.ExecuteNonQueryAsync(cancellationToken);
            // The rows of the thumbnails whose objects are gone (a file's rows are written only while it is ready or attached, so none appear later).
            await using var rows = new NpgsqlCommand(DeleteThumbnailsSql, connection, transaction);
            rows.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. removed] });
            await rows.ExecuteNonQueryAsync(cancellationToken);
        }

        if (!failed.IsEmpty)
        {
            await using var fail = new NpgsqlCommand(FailSql, connection, transaction);
            fail.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. failed] });
            fail.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await fail.ExecuteNonQueryAsync(cancellationToken);
            LogFailed(logger, JobName, failed.Count);
        }

        LogPurged(logger, JobName, removed.Count);
        return claimed.Count;
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - UploadUrlGrace });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1);
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job {Job} could not delete {Count} objects; they are retried later.")]
    private static partial void LogFailed(ILogger logger, string job, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} removed {Count} objects of deleted files.")]
    private static partial void LogPurged(ILogger logger, string job, int count);
}
