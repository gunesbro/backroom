using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Fires the reminders of saved messages (docs/contracts/phase-2.md, flow 5 and "Server details (step 18, saved and reminders)"; docs/adr/0006 and
/// 0010). Every run, as the maintenance role (which bypasses row-level security and reads only ids and the two times of <c>saved_items</c>), one
/// short transaction claims the due rows in a batch, <c>remind_at &lt;= now AND reminded_at IS NULL</c> over the partial index
/// <c>saved_items_due_idx</c>, skipping rows another worker holds, sets their <c>reminded_at</c> and writes one
/// <c>messaging.reminder-due.v1</c> event per row into the outbox in the same transaction (ids only). A row is claimed once: a redelivery of the
/// event is skipped by the consumer's inbox. The access check and the feed row are the consumer's, in the organization's own context
/// (<c>ReminderDueFeedHandler</c>): this role reads no access data and no content. Only runs with both <c>Features:SavedItems</c> and
/// <c>Features:ActivityFeed</c> on: without the feed there is nothing to write, so the reminders wait. Times come from <see cref="TimeProvider"/>.
/// Logs carry counts only.
/// </summary>
internal sealed partial class ReminderDueJob(
    SavedItemsFeature saved, ActivityFeed feed, TimeProvider timeProvider, IIdGenerator ids, ILogger<ReminderDueJob> logger, int batchSize = ReminderDueJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "messaging.reminder-due";

    public const int DefaultBatchSize = 500;

    // By saved_items_due_idx. $1: now, $2: limit. The claim and the rows it returns in one statement.
    private const string ClaimSql = """
        WITH due AS MATERIALIZED (
            SELECT org_id, account_id, message_id FROM messaging.saved_items
            WHERE remind_at IS NOT NULL AND reminded_at IS NULL AND remind_at <= $1
            ORDER BY remind_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE messaging.saved_items s
        SET reminded_at = $1
        FROM due
        WHERE s.org_id = due.org_id AND s.account_id = due.account_id AND s.message_id = due.message_id
        RETURNING s.org_id, s.account_id, s.message_id
        """;

    // The outbox rows of the claimed ones; the relay publishes them. $1 ids, $2 orgs, $3 payloads, $4 time.
    private const string OutboxSql = """
        INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at)
        SELECT t.id, t.org_id, $5, t.payload, $4
        FROM unnest($1::uuid[], $2::uuid[], $3::bytea[]) AS t(id, org_id, payload)
        """;

    // $1: now, $2: the bound.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(remind_at)
        FROM (SELECT remind_at FROM messaging.saved_items
              WHERE remind_at IS NOT NULL AND reminded_at IS NULL AND remind_at <= $1
              ORDER BY remind_at LIMIT $2) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromSeconds(10);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!saved.Enabled || !feed.Enabled)
        {
            return 0;
        }

        var now = StoredNow();
        var orgs = new List<Guid>();
        var accounts = new List<Guid>();
        var messages = new List<Guid>();
#pragma warning disable CA2100 // The statements are constants.
        await using (var claim = new NpgsqlCommand(ClaimSql, connection, transaction))
#pragma warning restore CA2100
        {
            claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = batchSize });
            await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                orgs.Add(reader.GetGuid(0));
                accounts.Add(reader.GetGuid(1));
                messages.Add(reader.GetGuid(2));
            }
        }

        if (orgs.Count == 0)
        {
            return 0;
        }

        var eventIds = new Guid[orgs.Count];
        var payloads = new byte[orgs.Count][];
        for (var index = 0; index < orgs.Count; index++)
        {
            eventIds[index] = ids.NewId();
            payloads[index] = IntegrationEventSerializer.Serialize(new ReminderDue(eventIds[index], orgs[index], now, accounts[index], messages[index]));
        }

#pragma warning disable CA2100 // The statements are constants.
        await using (var outbox = new NpgsqlCommand(OutboxSql, connection, transaction))
#pragma warning restore CA2100
        {
            outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = eventIds });
            outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. orgs] });
            outbox.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bytea, Value = payloads });
            outbox.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            outbox.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ReminderDue.EventType });
            await outbox.ExecuteNonQueryAsync(cancellationToken);
        }

        LogClaimed(logger, JobName, orgs.Count);
        return orgs.Count;
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!saved.Enabled || !feed.Enabled)
        {
            return new MaintenanceBacklog(0, null);
        }

        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = StoredNow() });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new MaintenanceBacklog(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    // PostgreSQL keeps microseconds.
    private DateTimeOffset StoredNow()
    {
        var now = timeProvider.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} claimed {Count} due reminders.")]
    private static partial void LogClaimed(ILogger logger, string job, int count);
}
