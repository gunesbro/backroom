using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;

namespace Backroom.Modules.Files.Infrastructure.Cleanup;

/// <summary>
/// Expires uploads nobody attached (docs/contracts/phase-2.md, flow 6, step 4; docs/adr/0010): a <c>pending</c> or <c>ready</c> file older than
/// <see cref="Lifetime"/> (24 hours) becomes <c>expired</c>, and <see cref="FileObjectPurgeJob"/> then removes its object. Scanning files are the scan
/// job's (it gives up on its own after its attempts); attached files belong to their message. Runs as the maintenance role, which reads state and time columns
/// only and updates <c>status</c> and <c>deleted_at</c>. Batches are bounded, go through <c>files_unattached_idx</c> and skip rows another transaction
/// holds (a send that attaches the file at that moment either wins and the file is skipped, or waits and then finds it expired). Releasing the
/// quota's reserved bytes (step 24) joins this statement with that step.
/// </summary>
internal sealed partial class FileUploadExpiryJob(TimeProvider timeProvider, ILogger<FileUploadExpiryJob> logger, int batchSize = FileUploadExpiryJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "files.upload-expiry";

    public const int DefaultBatchSize = 500;

    /// <summary>How long an upload may stay unattached.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    // $1: created_at cutoff, $2: limit, $3: now.
    private const string ExpireSql = """
        WITH due AS MATERIALIZED (
            SELECT id FROM files.files
            WHERE status IN ('pending', 'ready') AND created_at <= $1
            ORDER BY created_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE files.files f
        SET status = 'expired', deleted_at = $3
        FROM due
        WHERE f.id = due.id
        """;

    // $1: cutoff, $2: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(created_at)
        FROM (SELECT created_at FROM files.files WHERE status IN ('pending', 'ready') AND created_at <= $1 ORDER BY created_at LIMIT $2) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        await using var command = new NpgsqlCommand(ExpireSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - Lifetime });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        var expired = await command.ExecuteNonQueryAsync(cancellationToken);
        if (expired > 0)
        {
            LogExpired(logger, JobName, expired);
        }

        return expired;
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = timeProvider.GetUtcNow() - Lifetime });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1) + Lifetime;
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} expired {Count} unattached uploads.")]
    private static partial void LogExpired(ILogger logger, string job, int count);
}
