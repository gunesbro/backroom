using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Storage;

namespace Backroom.Modules.Files.Infrastructure.Cleanup;

/// <summary>
/// Removes the objects of deleted and expired files (docs/contracts/phase-2.md, flow 6, step 6: "Objects are deleted by a job within an hour"; docs/adr/0010).
/// A batch claims files whose object is still stored (<c>files_purge_idx</c>, <c>FOR UPDATE SKIP LOCKED</c>), deletes their objects through <see cref="IFileStorage"/>
/// (at most <see cref="Concurrency"/> at a time) and then sets <c>object_deleted_at</c>, all in the runner's transaction: when a delete fails the transaction
/// rolls back and the next run tries again, so no row says an object is gone while it is not (deleting a missing object is not an error). A file whose
/// upload URL may still be valid (<see cref="UploadUrlGrace"/> after its creation) waits, so a late <c>PUT</c> cannot leave an object behind. Runs every
/// <see cref="IntervalValue"/>, well inside the hour. The maintenance role reads ids, the status, the times and the storage key (never a name or type) and updates
/// <c>object_deleted_at</c>. Logs carry counts only. Thumbnails (step 25) add their objects to the same claim.
/// </summary>
internal sealed partial class FileObjectPurgeJob(IFileStorageProvider storageProvider, TimeProvider timeProvider, ILogger<FileObjectPurgeJob> logger, int batchSize = FileObjectPurgeJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "files.object-purge";

    public const int DefaultBatchSize = 50;

    /// <summary>Objects removed at once.</summary>
    public const int Concurrency = 8;

    /// <summary>The upload URL lives 15 minutes (<c>FileService.UploadUrlLifetime</c>); a minute more covers clock differences.</summary>
    public static readonly TimeSpan UploadUrlGrace = TimeSpan.FromMinutes(16);

    public static readonly TimeSpan IntervalValue = TimeSpan.FromMinutes(5);

    // $1: now, $2: created_at cutoff, $3: limit.
    private const string ClaimSql = """
        SELECT org_id, id, storage_key
        FROM files.files
        WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND deleted_at <= $1 AND created_at <= $2
        ORDER BY deleted_at
        LIMIT $3
        FOR UPDATE SKIP LOCKED
        """;

    private const string MarkSql = "UPDATE files.files SET object_deleted_at = $2 WHERE id = ANY($1)";

    // $1: now, $2: created_at cutoff, $3: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(deleted_at)
        FROM (SELECT deleted_at FROM files.files
              WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND deleted_at <= $1 AND created_at <= $2
              ORDER BY deleted_at LIMIT $3) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => IntervalValue;

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        var claimed = new List<(Guid OrgId, Guid Id, string Key)>();
        await using (var claim = new NpgsqlCommand(ClaimSql, connection, transaction))
        {
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - UploadUrlGrace });
            claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                claimed.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2)));
            }
        }

        if (claimed.Count == 0)
        {
            return 0;
        }

        await Parallel.ForEachAsync(
            claimed,
            new ParallelOptions { MaxDegreeOfParallelism = Concurrency, CancellationToken = cancellationToken },
            async (file, token) => await storageProvider.ForOrganization(file.OrgId).DeleteAsync(file.Key, token));

        await using var mark = new NpgsqlCommand(MarkSql, connection, transaction);
        mark.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. claimed.Select(file => file.Id)] });
        mark.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await mark.ExecuteNonQueryAsync(cancellationToken);
        LogPurged(logger, JobName, claimed.Count);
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} removed {Count} objects of deleted files.")]
    private static partial void LogPurged(ILogger logger, string job, int count);
}
