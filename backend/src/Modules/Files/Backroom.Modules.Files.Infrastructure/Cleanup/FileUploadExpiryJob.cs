using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;

namespace Backroom.Modules.Files.Infrastructure.Cleanup;

/// <summary>
/// Expires uploads nobody finished or attached (docs/contracts/phase-2.md, flow 6, step 4; flow 12, "File quota"; docs/adr/0010). A <c>pending</c> upload
/// (started, never completed) older than <see cref="PendingLifetime"/> (1 hour: its URL is valid for 15 minutes, so abandoned starts cannot hold the quota
/// for a day) and a <c>ready</c> file nobody attached older than <see cref="Lifetime"/> (24 hours) become <c>expired</c>, and <see cref="FileObjectPurgeJob"/>
/// then removes their objects. Scanning files are the scan job's (it gives up on its own after its attempts); attached files belong to their message. This job is
/// the contract's <c>files.reservation-release</c>: the same batch frees the quota's bytes, the reserved bytes of a pending upload and the used bytes of a ready one.
/// <para>
/// Runs as the maintenance role, which reads state, size and time columns only and updates <c>status</c>, <c>deleted_at</c> and the counters. A batch (500) never
/// waits for a file row: it claims the rows with <c>FOR UPDATE SKIP LOCKED</c> (a send that attaches the file at that moment either wins and the file is skipped,
/// or waits and then finds it expired), changes them, and only then takes the counter rows of every organization it touched in <c>org_id</c> order and updates
/// them once (<see cref="QuotaCounters"/>): files first, counters last, in a fixed order, so it cannot deadlock with a delete or another batch. A counter that is
/// missing or would go negative is recomputed from the files and logged; the batch carries on.
/// </para>
/// </summary>
internal sealed partial class FileUploadExpiryJob(TimeProvider timeProvider, ILogger<FileUploadExpiryJob> logger, int batchSize = FileUploadExpiryJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "files.upload-expiry";

    public const int DefaultBatchSize = 500;

    /// <summary>How long a ready file may stay unattached.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>How long a started upload may stay uncompleted; its upload URL is valid for 15 minutes.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromHours(1);

    // $1: pending cutoff, $2: ready cutoff, $3: limit. Rows another transaction holds are skipped, never waited for.
    private const string ClaimSql = """
        SELECT id, org_id, status, size FROM files.files
        WHERE (status = 'pending' AND created_at <= $1) OR (status = 'ready' AND created_at <= $2)
        ORDER BY created_at
        LIMIT $3
        FOR UPDATE SKIP LOCKED
        """;

    // $1: ids (locked by this transaction), $2: now.
    // A never completed upload is purged a second time 24 hours after its creation; so is an expired ready image that may still be given thumbnail objects by a worker's write that
    // is in flight (one hour after it expired; the same rule as FileStore.LatePurgeSql, with the columns this role may read).
    private const string ExpireSql = """
        UPDATE files.files f SET status = 'expired', deleted_at = $2, reserved_bytes = 0,
            final_purge_at = CASE
                WHEN f.status = 'pending' THEN f.created_at + interval '24 hours'
                WHEN f.kind = 'image' AND f.ready_at IS NOT NULL AND NOT EXISTS (SELECT 1 FROM files.thumbnails t WHERE t.file_id = f.id) THEN $2 + interval '1 hour' END
        WHERE f.id = ANY($1)
        """;

    // $1: pending cutoff, $2: ready cutoff, $3: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(due_at)
        FROM (
            SELECT created_at + CASE WHEN status = 'pending' THEN $4::interval ELSE $5::interval END AS due_at
            FROM files.files
            WHERE (status = 'pending' AND created_at <= $1) OR (status = 'ready' AND created_at <= $2)
            ORDER BY created_at LIMIT $3) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        var ids = new List<Guid>();
        var deltas = new List<QuotaDelta>();
        await using (var claim = new NpgsqlCommand(ClaimSql, connection, transaction))
        {
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - PendingLifetime });
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - Lifetime });
            claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
                var size = reader.GetInt64(3);
                // A pending upload held a reservation, a ready file used bytes.
                deltas.Add(string.Equals(reader.GetString(2), "pending", StringComparison.Ordinal)
                    ? new QuotaDelta(reader.GetGuid(1), 0, -size)
                    : new QuotaDelta(reader.GetGuid(1), -size, 0));
            }
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        await using (var expire = new NpgsqlCommand(ExpireSql, connection, transaction))
        {
            expire.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. ids] });
            expire.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await expire.ExecuteNonQueryAsync(cancellationToken);
        }

        await QuotaCounters.ApplyAsync(connection, transaction, deltas, JobName, logger, cancellationToken);
        LogExpired(logger, JobName, ids.Count);
        return ids.Count;
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - PendingLifetime });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - Lifetime });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = PendingLifetime });
        command.Parameters.Add(new NpgsqlParameter<TimeSpan> { TypedValue = Lifetime });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1);
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} expired {Count} unattached uploads.")]
    private static partial void LogExpired(ILogger logger, string job, int count);
}
