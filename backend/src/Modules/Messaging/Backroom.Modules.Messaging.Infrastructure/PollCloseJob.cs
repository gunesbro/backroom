using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Closes the polls whose end has passed (docs/contracts/phase-2.md, flow 4 "Polls", "Closing job" and "Server details (step 19, polls)"; docs/adr/0006, 0010
/// and 0012). Every run, as the maintenance role (which bypasses row-level security and reads no content column), one transaction handles up to
/// <see cref="DefaultBatchSize"/> polls: it claims open polls whose effective end (<c>closes_at</c>, else <c>created_at</c> + 30 days) is not after now, through
/// the partial index <c>polls_open_idx</c> with <c>FOR UPDATE SKIP LOCKED</c>, setting <c>closed_at</c> to the effective end (not to the time the job ran, so
/// the read does not change when the job catches up); deletes the vote rows of the anonymous ones; then, in the API's lock order (poll row first, then the
/// conversation, then the message), takes each conversation's change numbers in one statement (ordered by id, so two runs cannot deadlock) and gives every
/// closed poll's message its own number as <c>version_seq</c> (ADR 0012: <c>changed_after</c> and sync return the message again); and writes one
/// <c>messaging.poll-closed.v1</c> event per poll (ids and the number) into the outbox in the same transaction through
/// <c>messaging.enqueue_poll_closed</c>, whose consumer alone announces a close by the job. A poll the API closed or deleted meanwhile is not claimed (a
/// locked row is skipped, a closed one fails the filter, a deleted one has no row). It runs whatever the <c>Features:Polls</c> flag says: erasing the votes of
/// an anonymous poll is never behind a flag. Rows are changed in sets, not poll by poll; the runner's one transaction per batch holds the locks only for the
/// few statements, and <c>lock_timeout</c> keeps a batch from queueing behind a long API transaction (it fails and the next run retries). Times come from
/// <see cref="TimeProvider"/>. Logs carry counts only.
/// </summary>
internal sealed partial class PollCloseJob(TimeProvider timeProvider, IIdGenerator ids, ILogger<PollCloseJob> logger, int batchSize = PollCloseJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "messaging.poll-close";

    public const int DefaultBatchSize = 1000;

    /// <summary>The life of a poll without an end time (the API's <c>DefaultPollDuration</c>).</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromDays(30);

    // By polls_open_idx. $1: now, $2: limit. Polls with an end time.
    private const string ClaimWithEndSql = """
        WITH due AS MATERIALIZED (
            SELECT message_id FROM messaging.polls
            WHERE closed_at IS NULL AND closes_at <= $1
            ORDER BY closes_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE messaging.polls p
        SET closed_at = p.closes_at
        FROM due
        WHERE p.message_id = due.message_id AND p.closed_at IS NULL
        RETURNING p.org_id, p.message_id, p.anonymous
        """;

    // By polls_open_idx (closes_at IS NULL, then created_at). $1: the newest creation time that has reached 30 days, $2: limit. 720 hours, not "30 days":
    // an interval of days follows the session's time zone, hours do not.
    private const string ClaimWithoutEndSql = """
        WITH due AS MATERIALIZED (
            SELECT message_id FROM messaging.polls
            WHERE closed_at IS NULL AND closes_at IS NULL AND created_at <= $1
            ORDER BY created_at
            LIMIT $2
            FOR UPDATE SKIP LOCKED)
        UPDATE messaging.polls p
        SET closed_at = p.created_at + interval '720 hours'
        FROM due
        WHERE p.message_id = due.message_id AND p.closed_at IS NULL
        RETURNING p.org_id, p.message_id, p.anonymous
        """;

    // $1: the message ids of the anonymous polls. No dependants.
    private const string EraseVotesSql = "DELETE FROM messaging.poll_votes WHERE message_id = ANY($1)";

    // $1: the message ids.
    private const string ConversationsSql = "SELECT id, conversation_id FROM messaging.messages WHERE id = ANY($1)";

    // Rows are locked in id order (two runs that share conversations cannot deadlock), then each takes as many numbers as it has polls.
    // $1: conversation ids, $2: how many polls each, $3: their organizations.
    private const string TakeNumbersSql = """
        WITH locked AS MATERIALIZED (
            SELECT id FROM messaging.conversations WHERE id = ANY($1) ORDER BY id FOR UPDATE)
        UPDATE messaging.conversations c
        SET change_seq = c.change_seq + w.n
        FROM unnest($1, $2, $3) AS w(id, n, org_id), locked
        WHERE c.id = w.id AND c.org_id = w.org_id AND locked.id = c.id
        RETURNING c.id, c.change_seq
        """;

    // $1: message ids, $2: their numbers.
    private const string SetVersionsSql = """
        UPDATE messaging.messages m
        SET version_seq = v.seq
        FROM unnest($1, $2) AS v(id, seq)
        WHERE m.id = v.id
        """;

    // The outbox rows (the relay publishes them), through the one function the role may run: it fixes the event type and builds the ids-only payload.
    // $1 event ids, $2 organizations, $3 conversations, $4 messages, $5 numbers, $6 time.
    private const string OutboxSql = "SELECT messaging.enqueue_poll_closed($1, $2, $3, $4, $5, $6)";

    // $1: now, $2: the creation time that has reached 30 days, $3: the bound for each part.
    private const string BacklogSql = """
        SELECT count(*)::integer, min(ended) FROM (
            (SELECT closes_at AS ended FROM messaging.polls
             WHERE closed_at IS NULL AND closes_at <= $1
             ORDER BY closes_at LIMIT $3)
            UNION ALL
            (SELECT created_at + interval '720 hours' AS ended FROM messaging.polls
             WHERE closed_at IS NULL AND closes_at IS NULL AND created_at <= $2
             ORDER BY created_at LIMIT $3)) due
        """;

    public string Name => JobName;

    public TimeSpan Interval => TimeSpan.FromSeconds(30);

    public int BatchSize => batchSize;

    public async Task<int> RunBatchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = StoredNow();

        // A batch never queues behind a long API transaction on a conversation: it fails and the next run retries.
        await using (var timeout = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", connection, transaction))
        {
            await timeout.ExecuteNonQueryAsync(cancellationToken);
        }

        var orgs = new List<Guid>();
        var messages = new List<Guid>();
        var anonymous = new List<Guid>();
        await ClaimAsync(ClaimWithEndSql, now, batchSize, connection, transaction, orgs, messages, anonymous, cancellationToken);
        if (orgs.Count < batchSize)
        {
            await ClaimAsync(ClaimWithoutEndSql, now - DefaultDuration, batchSize - orgs.Count, connection, transaction, orgs, messages, anonymous, cancellationToken);
        }

        if (orgs.Count == 0)
        {
            return 0;
        }

        if (anonymous.Count > 0)
        {
#pragma warning disable CA2100 // The statements are constants.
            await using var erase = new NpgsqlCommand(EraseVotesSql, connection, transaction);
#pragma warning restore CA2100
            erase.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. anonymous] });
            await erase.ExecuteNonQueryAsync(cancellationToken);
        }

        var conversationOf = new Dictionary<Guid, Guid>(messages.Count);
#pragma warning disable CA2100 // The statements are constants.
        await using (var lookup = new NpgsqlCommand(ConversationsSql, connection, transaction))
#pragma warning restore CA2100
        {
            lookup.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. messages] });
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                conversationOf[reader.GetGuid(0)] = reader.GetGuid(1);
            }
        }

        // Polls whose message has no row cannot happen (a foreign key); a poll without one is closed and has no number.
        var polls = new List<(Guid Org, Guid Message, Guid Conversation)>(messages.Count);
        for (var index = 0; index < messages.Count; index++)
        {
            if (conversationOf.TryGetValue(messages[index], out var conversation))
            {
                polls.Add((orgs[index], messages[index], conversation));
            }
        }

        if (polls.Count > 0)
        {
            await NumberAndAnnounceAsync(polls, now, connection, transaction, cancellationToken);
        }

        LogClosed(logger, JobName, orgs.Count);
        return orgs.Count;
    }

    private async Task NumberAndAnnounceAsync(
        List<(Guid Org, Guid Message, Guid Conversation)> polls, DateTimeOffset now, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var counts = new SortedDictionary<Guid, (Guid Org, int Count)>();
        foreach (var (org, _, conversation) in polls)
        {
            counts[conversation] = (org, counts.TryGetValue(conversation, out var entry) ? entry.Count + 1 : 1);
        }

        var lastSeq = new Dictionary<Guid, long>(counts.Count);
#pragma warning disable CA2100 // The statements are constants.
        await using (var take = new NpgsqlCommand(TakeNumbersSql, connection, transaction))
#pragma warning restore CA2100
        {
            take.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. counts.Keys] });
            take.Parameters.Add(new NpgsqlParameter<int[]> { TypedValue = [.. counts.Values.Select(entry => entry.Count)] });
            take.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. counts.Values.Select(entry => entry.Org)] });
            await using var reader = await take.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lastSeq[reader.GetGuid(0)] = reader.GetInt64(1);
            }
        }

        // The conversation's numbers are last - count + 1 .. last, given to its polls in order.
        var next = counts.ToDictionary(entry => entry.Key, entry => lastSeq[entry.Key] - entry.Value.Count + 1);
        var messageIds = new Guid[polls.Count];
        var conversationIds = new Guid[polls.Count];
        var orgIds = new Guid[polls.Count];
        var eventIds = new Guid[polls.Count];
        var seqs = new long[polls.Count];
        for (var index = 0; index < polls.Count; index++)
        {
            var (org, message, conversation) = polls[index];
            messageIds[index] = message;
            conversationIds[index] = conversation;
            orgIds[index] = org;
            eventIds[index] = ids.NewId();
            seqs[index] = next[conversation]++;
        }

#pragma warning disable CA2100 // The statements are constants.
        await using (var versions = new NpgsqlCommand(SetVersionsSql, connection, transaction))
#pragma warning restore CA2100
        {
            versions.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = messageIds });
            versions.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = seqs });
            await versions.ExecuteNonQueryAsync(cancellationToken);
        }

#pragma warning disable CA2100 // The statements are constants.
        await using var outbox = new NpgsqlCommand(OutboxSql, connection, transaction);
#pragma warning restore CA2100
        outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = eventIds });
        outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = orgIds });
        outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = conversationIds });
        outbox.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = messageIds });
        outbox.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = seqs });
        outbox.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await outbox.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task ClaimAsync(
        string sql, DateTimeOffset bound, int limit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<Guid> orgs, List<Guid> messages, List<Guid> anonymous, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The statements are constants.
        await using var claim = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = bound });
        claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            orgs.Add(reader.GetGuid(0));
            messages.Add(reader.GetGuid(1));
            if (reader.GetBoolean(2))
            {
                anonymous.Add(reader.GetGuid(1));
            }
        }
    }

    public async Task<MaintenanceBacklog> MeasureBacklogAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = StoredNow();
        await using var command = new NpgsqlCommand(BacklogSql, connection);
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - DefaultDuration });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = MaintenanceBacklog.MaxCount });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new MaintenanceBacklog(Math.Min(reader.GetInt32(0), MaintenanceBacklog.MaxCount), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    // PostgreSQL keeps microseconds.
    private DateTimeOffset StoredNow()
    {
        var now = timeProvider.GetUtcNow();
        return new DateTimeOffset(now.UtcTicks - (now.UtcTicks % (TimeSpan.TicksPerMillisecond / 1000)), TimeSpan.Zero);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Job {Job} closed {Count} polls.")]
    private static partial void LogClosed(ILogger logger, string job, int count);
}
