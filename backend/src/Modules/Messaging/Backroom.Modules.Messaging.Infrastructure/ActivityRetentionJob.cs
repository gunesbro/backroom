using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Messaging.Application.Feed;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Deletes feed rows older than <see cref="ActivityFeed.Retention"/> (docs/adr/0011, "Content and retention"; docs/adr/0010). Runs as the
/// maintenance role, which reads only the key and <c>created_at</c> of <c>messaging.activity</c> (never the kind, the conversation, the message
/// or the actor) and holds <c>DELETE</c>. Batches are bounded and skip rows another transaction holds. The cursor rows stay, so a person's
/// numbers never go back. <c>feed_pending</c> marks older than the retention go too, in the same bounded batches (they hold only ids and a time): a cursor that old needs a full resync anyway (ADR 0011), and the stuck event stays in the dead-letter queue with its alert.
/// </summary>
internal sealed partial class ActivityRetentionJob(TimeProvider timeProvider, ILogger<ActivityRetentionJob> logger, int batchSize = ActivityRetentionJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "messaging.activity-retention";

    public const int DefaultBatchSize = 1000;

    // By activity_created_idx. $1: created_at cutoff, $2: limit.
    private const string DeleteSql = """
        WITH old AS MATERIALIZED (
            SELECT org_id, account_id, seq FROM messaging.activity
            WHERE created_at <= $1
            ORDER BY created_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        DELETE FROM messaging.activity a
        USING old
        WHERE a.org_id = old.org_id AND a.account_id = old.account_id AND a.seq = old.seq
        """;

    // By feed_pending_created_idx. $1: created_at cutoff, $2: limit.
    private const string DeletePendingSql = """
        WITH old AS MATERIALIZED (
            SELECT org_id, event_id FROM messaging.feed_pending
            WHERE created_at <= $1
            ORDER BY created_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        DELETE FROM messaging.feed_pending p
        USING old
        WHERE p.org_id = old.org_id AND p.event_id = old.event_id
        """;

    // $1: cutoff, $2: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(created_at)
        FROM (SELECT created_at FROM (
                  (SELECT created_at FROM messaging.activity WHERE created_at <= $1 ORDER BY created_at LIMIT $2)
                  UNION ALL
                  (SELECT created_at FROM messaging.feed_pending WHERE created_at <= $1 ORDER BY created_at LIMIT $2)) both_tables
              ORDER BY created_at
              LIMIT $2) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var deleted = await DeleteAsync(DeleteSql, connection, transaction, cancellationToken);
        var pending = await DeleteAsync(DeletePendingSql, connection, transaction, cancellationToken);
        if (deleted + pending > 0)
        {
            LogDeleted(logger, JobName, deleted, pending);
        }

        // Each statement is bounded by the batch size; equal to it means there may be more, so the runner goes on.
        return Math.Max(deleted, pending);
    }

    private async Task<int> DeleteAsync(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // Only the two constant statements above reach here.
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = timeProvider.GetUtcNow() - ActivityFeed.Retention });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = timeProvider.GetUtcNow() - ActivityFeed.Retention });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1) + ActivityFeed.Retention;
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} deleted {Count} feed rows and {Pending} pending marks past their retention.")]
    private static partial void LogDeleted(ILogger logger, string job, int count, int pending);
}
