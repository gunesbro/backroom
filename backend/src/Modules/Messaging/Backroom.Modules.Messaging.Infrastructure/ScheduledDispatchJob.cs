using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.Modules.Messaging.Application.Scheduled;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Finds the scheduled messages that are due and hands them to the consumer (docs/contracts/phase-2.md, "Server details (step 18)"; docs/adr/0006: jobs store their
/// schedule in PostgreSQL; docs/adr/0010). Runs every 10 seconds as the maintenance role, which reads only state and time columns of
/// <c>messaging.scheduled_messages</c> (never the content, the author or the conversation) and may insert into the outbox. One short transaction per batch:
/// (1) it claims up to <see cref="DefaultBatchSize"/> due rows, oldest first, through the partial index on pending rows with <c>FOR UPDATE SKIP LOCKED</c>, by
/// giving each a lease of <see cref="Lease"/> and counting an attempt, and (2) writes one <c>messaging.scheduled-message-due.v1</c> (ids only) per claimed row
/// into the outbox in the same transaction. The send itself runs in the consumer, in the organization's context, as the author, through the regular send
/// path. A row whose event never leads to a send (a lost event, a consumer that keeps failing) becomes due again when the lease ends, and fails as
/// <c>delivery_failed</c> after <see cref="MaxAttempts"/> attempts, so a poison row cannot loop for ever; that failure is announced by a due event too, which the consumer turns into the feed row and the live event. Logs carry the job name and counts only.
/// </summary>
internal sealed partial class ScheduledDispatchJob(TimeProvider timeProvider, ILogger<ScheduledDispatchJob> logger, int batchSize = ScheduledDispatchJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "messaging.scheduled-dispatch";

    public const int DefaultBatchSize = 100;

    /// <summary>How long a claimed row is left alone: far longer than a delivery takes, so a slow consumer is not raced; short enough to recover from a lost event.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    /// <summary>Claims a row gets before it fails: with the lease, about an hour for the relay or the consumer to come back.</summary>
    public const int MaxAttempts = 12;

    // By scheduled_messages_due_idx. $1: now, $2: limit, $3: the lease's end, $4: the attempts a row gets before it fails.
    private const string ClaimSql = """
        WITH due AS MATERIALIZED (
            SELECT org_id, id FROM messaging.scheduled_messages
            WHERE status = 'pending' AND send_at <= $1 AND (claimed_until IS NULL OR claimed_until <= $1)
            ORDER BY send_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE messaging.scheduled_messages s SET
            attempts = s.attempts + 1,
            claimed_until = $3,
            status = CASE WHEN s.attempts >= $4 THEN 'failed' ELSE s.status END,
            failure_code = CASE WHEN s.attempts >= $4 THEN 'delivery_failed' ELSE s.failure_code END,
            failed_at = CASE WHEN s.attempts >= $4 THEN $1 ELSE s.failed_at END
        FROM due
        WHERE s.org_id = due.org_id AND s.id = due.id
        RETURNING s.org_id, s.id, s.status
        """;

    // $1 ids, $2 organization ids, $3 payloads, $4 event type, $5 time.
    private const string OutboxSql = """
        INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at)
        SELECT e.id, e.org_id, $4, e.payload, $5 FROM unnest($1::uuid[], $2::uuid[], $3::bytea[]) AS e(id, org_id, payload)
        """;

    // $1: now, $2: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(send_at)
        FROM (SELECT send_at FROM messaging.scheduled_messages
              WHERE status = 'pending' AND send_at <= $1 AND (claimed_until IS NULL OR claimed_until <= $1)
              ORDER BY send_at
              LIMIT $2) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromSeconds(10);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = timeProvider.GetUtcNow();
        var claimed = new List<(Guid OrgId, Guid Id, bool GaveUp)>();
        var failed = 0;
        await using (var command = new NpgsqlCommand(ClaimSql, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now + Lease });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaxAttempts });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var gaveUp = !string.Equals(reader.GetString(2), ScheduledStatus.Pending, StringComparison.Ordinal);
                claimed.Add((reader.GetGuid(0), reader.GetGuid(1), gaveUp));
                if (gaveUp)
                {
                    failed++;
                }
            }
        }

        if (claimed.Count > 0)
        {
            var eventIds = new Guid[claimed.Count];
            var payloads = new byte[claimed.Count][];
            for (var index = 0; index < claimed.Count; index++)
            {
                eventIds[index] = Guid.CreateVersion7(now);
                payloads[index] = IntegrationEventSerializer.Serialize(new ScheduledMessageDue(eventIds[index], claimed[index].OrgId, now, claimed[index].Id, claimed[index].GaveUp));
            }

            await using var outbox = new NpgsqlCommand(OutboxSql, connection, transaction);
            outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = eventIds });
            outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. claimed.Select(row => row.OrgId)] });
            outbox.Parameters.Add(new NpgsqlParameter<byte[][]> { TypedValue = payloads });
            outbox.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ScheduledMessageDue.EventType });
            outbox.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await outbox.ExecuteNonQueryAsync(cancellationToken);
        }

        if (claimed.Count > 0)
        {
            LogDispatched(logger, JobName, claimed.Count, failed);
        }

        return claimed.Count;
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = timeProvider.GetUtcNow() });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var oldest = await reader.IsDBNullAsync(1, cancellationToken) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(1);
        return new MaintenanceBacklog(reader.GetInt32(0), oldest);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Job {Job} claimed {Count} due scheduled messages and failed {Failed} that ran out of attempts.")]
    private static partial void LogDispatched(ILogger logger, string job, int count, int failed);
}
