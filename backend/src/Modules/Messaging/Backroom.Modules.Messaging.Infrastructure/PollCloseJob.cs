using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Closes the polls whose end has passed (docs/contracts/phase-2.md, flow 4 "Polls", "Closing job" and "Server details (step 19, polls)"; docs/adr/0006, 0010
/// and 0012). Every run, as the maintenance role (which bypasses row-level security and reads no content column), one transaction handles up to
/// <see cref="DefaultBatchSize"/> polls. <b>The job never waits for a row the API holds</b>: (1) it picks candidate polls whose effective end
/// (<c>closes_at</c>, else <c>created_at</c> + 30 days) is not after now, through the partial index <c>polls_open_idx</c>, without locking; (2) it locks their
/// conversations with <c>FOR NO KEY UPDATE SKIP LOCKED</c> (a conversation a send, a vote or a close holds is left for the next run); (3) it claims, with
/// <c>FOR NO KEY UPDATE SKIP LOCKED</c> on the poll row and its message row together, only the due polls of the conversations it holds, setting <c>closed_at</c> to
/// the effective end (not to the time the job ran, so the read does not change when the job catches up); (4) deletes the vote rows of the anonymous ones; (5)
/// takes each held conversation's change numbers in one statement and gives every closed poll's message its own <c>version_seq</c> (ADR 0012:
/// <c>changed_after</c> and sync return the message again); and (6) writes one <c>messaging.poll-closed.v1</c> event per poll (ids and the number) into the
/// outbox in the same transaction through <c>messaging.enqueue_poll_closed</c>, whose consumer alone announces a close by the job. No step waits: the
/// conversation, poll and message locks are all taken with <c>SKIP LOCKED</c> and everything after them touches only rows the transaction holds, so the
/// job cannot be part of a deadlock cycle with the API's order (poll row, then conversation, then message), whatever order the job itself takes them in.
/// A poll the API closed or deleted meanwhile is not claimed (a locked row is skipped, a closed one fails the filter, a deleted one has no row); a poll the
/// job skipped is picked up by the next run. It runs whatever the <c>Features:Polls</c> flag says: erasing the votes of an anonymous poll is never behind a
/// flag. Rows are changed in sets inside the runner's one transaction per batch; the batch is small (200) so the locks are held for a few statements only.
/// Times come from <see cref="TimeProvider"/>. Logs carry counts only.
/// </summary>
internal sealed partial class PollCloseJob(TimeProvider timeProvider, IIdGenerator ids, ILogger<PollCloseJob> logger, int batchSize = PollCloseJob.DefaultBatchSize)
    : IMaintenanceJob, IMaintenanceBacklog
{
    public const string JobName = "messaging.poll-close";

    public const int DefaultBatchSize = 200;

    /// <summary>The life of a poll without an end time (the API's <c>DefaultPollDuration</c>).</summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromDays(30);

    // The conversations of the due polls, by polls_open_idx, unlocked. $1: now, $2: limit. Polls with an end time.
    private const string CandidatesWithEndSql = """
        SELECT DISTINCT m.conversation_id
        FROM (SELECT message_id FROM messaging.polls WHERE closed_at IS NULL AND closes_at <= $1 ORDER BY closes_at LIMIT $2) c
        JOIN messaging.messages m ON m.id = c.message_id
        """;

    // $1: the newest creation time that has reached 30 days, $2: limit. Polls without an end time.
    private const string CandidatesWithoutEndSql = """
        SELECT DISTINCT m.conversation_id
        FROM (SELECT message_id FROM messaging.polls WHERE closed_at IS NULL AND closes_at IS NULL AND created_at <= $1 ORDER BY created_at LIMIT $2) c
        JOIN messaging.messages m ON m.id = c.message_id
        """;

    // The conversations that are free, in id order. $1: conversation ids. A held one is left out, never waited for.
    private const string LockConversationsSql = """
        SELECT id FROM messaging.conversations WHERE id = ANY($1) ORDER BY id FOR NO KEY UPDATE SKIP LOCKED
        """;

    // Claims the due polls of the held conversations: poll row and message row are locked together or the poll is skipped. By polls_open_idx.
    // $1: now, $2: limit, $3: held conversation ids. Polls with an end time.
    private const string ClaimWithEndSql = """
        WITH due AS MATERIALIZED (
            SELECT p.message_id, m.conversation_id
            FROM messaging.polls p JOIN messaging.messages m ON m.id = p.message_id
            WHERE p.closed_at IS NULL AND p.closes_at <= $1 AND m.conversation_id = ANY($3)
            ORDER BY p.closes_at
            LIMIT $2
            FOR NO KEY UPDATE OF p, m SKIP LOCKED)
        UPDATE messaging.polls p
        SET closed_at = p.closes_at
        FROM due
        WHERE p.message_id = due.message_id AND p.closed_at IS NULL
        RETURNING p.org_id, p.message_id, p.anonymous, due.conversation_id
        """;

    // $1: the newest creation time that has reached 30 days, $2: limit, $3: held conversation ids. 720 hours, not "30 days":
    // an interval of days follows the session's time zone, hours do not.
    private const string ClaimWithoutEndSql = """
        WITH due AS MATERIALIZED (
            SELECT p.message_id, m.conversation_id
            FROM messaging.polls p JOIN messaging.messages m ON m.id = p.message_id
            WHERE p.closed_at IS NULL AND p.closes_at IS NULL AND p.created_at <= $1 AND m.conversation_id = ANY($3)
            ORDER BY p.created_at
            LIMIT $2
            FOR NO KEY UPDATE OF p, m SKIP LOCKED)
        UPDATE messaging.polls p
        SET closed_at = p.created_at + interval '720 hours'
        FROM due
        WHERE p.message_id = due.message_id AND p.closed_at IS NULL
        RETURNING p.org_id, p.message_id, p.anonymous, due.conversation_id
        """;

    // $1: the message ids of the anonymous polls. No dependants.
    private const string EraseVotesSql = "DELETE FROM messaging.poll_votes WHERE message_id = ANY($1)";

    // The conversations are held already: each takes as many numbers as it has polls. $1: conversation ids, $2: how many polls each, $3: their organizations.
    private const string TakeNumbersSql = """
        UPDATE messaging.conversations c
        SET change_seq = c.change_seq + w.n
        FROM unnest($1, $2, $3) AS w(id, n, org_id)
        WHERE c.id = w.id AND c.org_id = w.org_id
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

        // (1) and (2): the conversations of the due polls that are free right now.
        var wanted = new HashSet<Guid>();
        await CandidatesAsync(CandidatesWithEndSql, now, batchSize, connection, transaction, wanted, cancellationToken);
        await CandidatesAsync(CandidatesWithoutEndSql, now - DefaultDuration, batchSize, connection, transaction, wanted, cancellationToken);
        if (wanted.Count == 0)
        {
            return 0;
        }

        var held = new List<Guid>(wanted.Count);
#pragma warning disable CA2100 // The statements are constants.
        await using (var lockConversations = new NpgsqlCommand(LockConversationsSql, connection, transaction))
#pragma warning restore CA2100
        {
            lockConversations.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. wanted] });
            await using var reader = await lockConversations.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                held.Add(reader.GetGuid(0));
            }
        }

        if (held.Count == 0)
        {
            return 0;
        }

        // (3): the due polls of the conversations this transaction holds.
        var polls = new List<(Guid Org, Guid Message, Guid Conversation)>();
        var anonymous = new List<Guid>();
        await ClaimAsync(ClaimWithEndSql, now, batchSize, held, connection, transaction, polls, anonymous, cancellationToken);
        if (polls.Count < batchSize)
        {
            await ClaimAsync(ClaimWithoutEndSql, now - DefaultDuration, batchSize - polls.Count, held, connection, transaction, polls, anonymous, cancellationToken);
        }

        if (polls.Count == 0)
        {
            return 0;
        }

        // (4)
        if (anonymous.Count > 0)
        {
#pragma warning disable CA2100 // The statements are constants.
            await using var erase = new NpgsqlCommand(EraseVotesSql, connection, transaction);
#pragma warning restore CA2100
            erase.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. anonymous] });
            await erase.ExecuteNonQueryAsync(cancellationToken);
        }

        // (5) and (6)
        await NumberAndAnnounceAsync(polls, now, connection, transaction, cancellationToken);
        LogClosed(logger, JobName, polls.Count);
        return polls.Count;
    }

    private static async Task CandidatesAsync(
        string sql, DateTimeOffset bound, int limit, NpgsqlConnection connection, NpgsqlTransaction transaction, HashSet<Guid> conversations, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The statements are constants.
        await using var command = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = bound });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            conversations.Add(reader.GetGuid(0));
        }
    }

    private async Task NumberAndAnnounceAsync(
        List<(Guid Org, Guid Message, Guid Conversation)> claimed, DateTimeOffset now, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        var counts = new SortedDictionary<Guid, (Guid Org, int Count)>();
        foreach (var (org, _, conversation) in claimed)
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

        // A conversation that took no number (it cannot happen: it is held and its row exists) leaves its polls closed without a number or an event, never
        // an exception that would wedge the batch: the read shows them closed at their end all the same.
        var polls = claimed.Where(poll => lastSeq.ContainsKey(poll.Conversation)).ToList();
        if (polls.Count == 0)
        {
            return;
        }

        counts = new SortedDictionary<Guid, (Guid Org, int Count)>(counts.Where(entry => lastSeq.ContainsKey(entry.Key)).ToDictionary(entry => entry.Key, entry => entry.Value));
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
        string sql, DateTimeOffset bound, int limit, List<Guid> held, NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<(Guid Org, Guid Message, Guid Conversation)> polls, List<Guid> anonymous, CancellationToken cancellationToken)
    {
#pragma warning disable CA2100 // The statements are constants.
        await using var claim = new NpgsqlCommand(sql, connection, transaction);
#pragma warning restore CA2100
        claim.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = bound });
        claim.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        claim.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. held] });
        await using var reader = await claim.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            polls.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(3)));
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
