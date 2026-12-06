using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Polls;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Polls, their options and votes (docs/contracts/phase-2.md, "Server details (step 19, polls)"); row-level security limits every statement to the entered
/// organization. Every read is one statement (options and the reader's own choice come with the poll) and every list is bounded.
/// </summary>
internal sealed class PollStore(DatabaseSession session) : IPollStore
{
    // The poll, its message's conversation, author and version, the options in order and the account's own vote of each option, in one statement of
    // primary-key probes (a poll has at most 10 options). A deleted message has no poll left, but the join says so too. The locking form takes the poll
    // row only ("OF p"): the message and option rows are not locked.
    private const string FindSql = """
        SELECT m.conversation_id, m.author_account_id, m.version_seq, p.question, p.multiple, p.anonymous, p.results_visibility, p.voter_count,
               p.created_at, p.closes_at, p.closed_at, o.option_id, o.text, o.vote_count, v.option_id IS NOT NULL
        FROM messaging.polls p
        JOIN messaging.messages m ON m.id = p.message_id AND m.deleted_at IS NULL
        JOIN messaging.poll_options o ON o.message_id = p.message_id
        LEFT JOIN messaging.poll_votes v ON v.message_id = o.message_id AND v.option_id = o.option_id AND v.account_id = $2
        WHERE p.message_id = $1
        ORDER BY o.position
        """;

    private const string FindForUpdateSql = FindSql + "\nFOR UPDATE OF p";

    private const string LockSql = "SELECT 1 FROM messaging.polls WHERE message_id = $1 FOR UPDATE";

    // The poll and its options in one statement (the data-modifying CTE runs although the main statement does not read it).
    private const string AddSql = """
        WITH p AS (
            INSERT INTO messaging.polls (org_id, message_id, question, multiple, anonymous, results_visibility, created_at, closes_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            RETURNING 1)
        INSERT INTO messaging.poll_options (org_id, message_id, option_id, position, text)
        SELECT $1, $2, t.ordinal, t.ordinal, t.text
        FROM unnest($9::text[]) WITH ORDINALITY AS t(text, ordinal)
        """;

    // $1 message, $2 account, $3 the new choice, $4 organization, $5 now. "prior" is the choice as the statement starts, "gone" the votes no longer
    // chosen (deleted), "added" the new ones; the counts of the options move by one for each. Returns how many votes went, how many came and how many
    // the person had before (the voter count needs to know whether this is their first vote).
    private const string ReplaceVotesSql = """
        WITH prior AS (SELECT option_id FROM messaging.poll_votes WHERE message_id = $1 AND account_id = $2),
        gone AS (
            DELETE FROM messaging.poll_votes WHERE message_id = $1 AND account_id = $2 AND NOT (option_id = ANY($3))
            RETURNING option_id),
        added AS (
            INSERT INTO messaging.poll_votes (org_id, message_id, account_id, option_id, created_at)
            SELECT $4, $1, $2, o, $5 FROM unnest($3::int[]) AS o
            WHERE NOT EXISTS (SELECT 1 FROM prior WHERE prior.option_id = o)
            RETURNING option_id),
        moved AS (
            UPDATE messaging.poll_options po
            SET vote_count = po.vote_count
                + CASE WHEN po.option_id IN (SELECT option_id FROM added) THEN 1 ELSE 0 END
                - CASE WHEN po.option_id IN (SELECT option_id FROM gone) THEN 1 ELSE 0 END
            WHERE po.message_id = $1 AND (po.option_id IN (SELECT option_id FROM added) OR po.option_id IN (SELECT option_id FROM gone))
            RETURNING 1)
        SELECT (SELECT count(*) FROM gone)::int, (SELECT count(*) FROM added)::int, (SELECT count(*) FROM prior)::int
        """;

    private const string AddVoterSql = "UPDATE messaging.polls SET voter_count = voter_count + 1 WHERE message_id = $1";

    private const string RemoveVotesSql = """
        WITH gone AS (DELETE FROM messaging.poll_votes WHERE message_id = $1 AND account_id = $2 RETURNING option_id),
        moved AS (
            UPDATE messaging.poll_options po SET vote_count = po.vote_count - 1
            WHERE po.message_id = $1 AND po.option_id IN (SELECT option_id FROM gone)
            RETURNING 1),
        voter AS (
            UPDATE messaging.polls SET voter_count = voter_count - 1
            WHERE message_id = $1 AND EXISTS (SELECT 1 FROM gone)
            RETURNING 1)
        SELECT count(*)::int FROM gone
        """;

    // Close and, for an anonymous poll, erase the mapping in the same statement (and so the same transaction): only the counts remain.
    private const string CloseSql = """
        WITH closed AS (
            UPDATE messaging.polls SET closed_at = $2 WHERE message_id = $1 AND closed_at IS NULL RETURNING anonymous),
        erased AS (
            DELETE FROM messaging.poll_votes WHERE message_id = $1 AND EXISTS (SELECT 1 FROM closed WHERE anonymous)
            RETURNING 1)
        SELECT count(*)::int FROM closed
        """;

    // Newest vote first by (created_at, account_id), served by poll_votes_option_idx.
    private const string ListVotersSql = """
        SELECT account_id, created_at
        FROM messaging.poll_votes
        WHERE message_id = $1 AND option_id = $2 AND (created_at, account_id) < ($3, $4)
        ORDER BY created_at DESC, account_id DESC
        LIMIT $5
        """;

    public async Task AddAsync(NewPoll poll, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(poll);
        await using var command = new NpgsqlCommand(AddSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = poll.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = poll.MessageId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = poll.Question });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = poll.Multiple });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = poll.Anonymous });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = poll.ResultsVisibility });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = poll.CreatedAt });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset?> { TypedValue = poll.ClosesAt });
        command.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = [.. poll.Options] });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PollRecord?> FindAsync(Guid messageId, Guid accountId, bool forUpdate, CancellationToken cancellationToken)
    {
        // Both texts are constants of this class; no input reaches the statement.
#pragma warning disable CA2100
        await using var command = new NpgsqlCommand(forUpdate ? FindForUpdateSql : FindSql, session.Connection, session.Transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var options = new List<PollOptionRecord>(10);
        PollRecord? poll = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            poll ??= new PollRecord(
                messageId,
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5),
                reader.GetString(6),
                reader.GetInt32(7),
                reader.GetFieldValue<DateTimeOffset>(8),
                reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
                reader.IsDBNull(10) ? null : reader.GetFieldValue<DateTimeOffset>(10),
                options);
            options.Add(new PollOptionRecord(reader.GetInt32(11), reader.GetString(12), reader.GetInt32(13), reader.GetBoolean(14)));
        }

        return poll;
    }

    public async Task LockAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await command.ExecuteScalarAsync(cancellationToken);
    }

    public async Task<bool> ReplaceVotesAsync(
        Guid organizationId, Guid messageId, Guid accountId, IReadOnlyList<int> optionIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(optionIds);
        int gone;
        int added;
        int prior;
        await using (var command = new NpgsqlCommand(ReplaceVotesSql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
            command.Parameters.Add(new NpgsqlParameter<int[]> { TypedValue = [.. optionIds] });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            gone = reader.GetInt32(0);
            added = reader.GetInt32(1);
            prior = reader.GetInt32(2);
        }

        // A person's first vote makes them a voter; later changes keep the voter count.
        if (prior == 0 && added > 0)
        {
            await using var voter = new NpgsqlCommand(AddVoterSql, session.Connection, session.Transaction);
            voter.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
            await voter.ExecuteNonQueryAsync(cancellationToken);
        }

        return gone > 0 || added > 0;
    }

    public async Task<bool> RemoveVotesAsync(Guid messageId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RemoveVotesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) > 0;
    }

    public async Task<bool> CloseAsync(Guid messageId, DateTimeOffset closedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CloseSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = closedAt });
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0) > 0;
    }

    public async Task<IReadOnlyList<PollVoter>> ListVotersAsync(
        Guid messageId, int optionId, DateTimeOffset beforeAt, Guid beforeId, int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListVotersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = optionId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = beforeAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = beforeId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var voters = new List<PollVoter>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            voters.Add(new PollVoter(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        return voters;
    }
}
