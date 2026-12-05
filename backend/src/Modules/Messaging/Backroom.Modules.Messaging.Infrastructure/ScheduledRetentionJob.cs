using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Messaging.Application.Scheduled;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Deletes failed scheduled messages, content included, <see cref="ScheduledMessagesFeature.FailedRetention"/> (7 days) after they failed (docs/contracts/phase-2.md,
/// "Server details (step 18)"; docs/adr/0010). Runs as the maintenance role, which reads only state and time columns and holds <c>DELETE</c>. It also runs with
/// <c>Features:ScheduledMessages</c> off: it erases content, so a stored draft never outlives its retention. Batches are bounded, go through the partial index on
/// failed rows and skip rows another transaction holds.
/// </summary>
internal sealed partial class ScheduledRetentionJob(TimeProvider timeProvider, ILogger<ScheduledRetentionJob> logger, int batchSize = ScheduledRetentionJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "messaging.scheduled-retention";

    public const int DefaultBatchSize = 1000;

    // By scheduled_messages_failed_idx. $1: failed_at cutoff, $2: limit.
    private const string DeleteSql = """
        WITH old AS MATERIALIZED (
            SELECT org_id, id FROM messaging.scheduled_messages
            WHERE status = 'failed' AND failed_at <= $1
            ORDER BY failed_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        DELETE FROM messaging.scheduled_messages s
        USING old
        WHERE s.org_id = old.org_id AND s.id = old.id
        """;

    // $1: cutoff, $2: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(failed_at)
        FROM (SELECT failed_at FROM messaging.scheduled_messages WHERE status = 'failed' AND failed_at <= $1 ORDER BY failed_at LIMIT $2) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(DeleteSql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = timeProvider.GetUtcNow() - ScheduledMessagesFeature.FailedRetention });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        if (deleted > 0)
        {
            LogDeleted(logger, JobName, deleted);
        }

        return deleted;
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = timeProvider.GetUtcNow() - ScheduledMessagesFeature.FailedRetention });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1) + ScheduledMessagesFeature.FailedRetention;
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} deleted {Count} failed scheduled messages past their retention.")]
    private static partial void LogDeleted(ILogger logger, string job, int count);
}
