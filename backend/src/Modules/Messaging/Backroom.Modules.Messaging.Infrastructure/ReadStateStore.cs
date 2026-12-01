using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.ReadStates;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// <c>messaging.read_states</c>: one row per account and conversation (primary key <c>(account_id, conversation_id)</c>), under row-level
/// security; every statement names the account it reads or writes. Seen lists and counts read <c>read_states_seen_idx</c>; the seen fan-out
/// reads <c>messages_unread_idx</c>.
/// </summary>
internal sealed class ReadStateStore(DatabaseSession session) : IReadStateStore
{
    private const string LockSql = """
        SELECT last_read_seq, seen_seq, version FROM messaging.read_states
        WHERE account_id = $1 AND conversation_id = $2
        FOR UPDATE
        """;

    private const string DefaultSql = """
        SELECT COALESCE((
            SELECT joined_seq FROM messaging.conversation_members
            WHERE org_id = $1 AND conversation_id = $2 AND account_id = $3 AND left_at IS NULL), 0)
        """;

    private const string InsertSql = """
        INSERT INTO messaging.read_states (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7)
        ON CONFLICT (account_id, conversation_id) DO NOTHING
        """;

    private const string UpdateSql = """
        UPDATE messaging.read_states SET last_read_seq = $3, seen_seq = $4, version = $5, updated_at = $6
        WHERE account_id = $1 AND conversation_id = $2
        """;

    // Forward only, version untouched. The seen_seq before comes from the statement's snapshot: a concurrent change committed in between
    // can make it lower than the row's, which only repeats a SeenChanged the other request announced too (never one for an unseen message).
    private const string AdvanceOnSendSql = """
        WITH previous AS (
            SELECT seen_seq FROM messaging.read_states WHERE account_id = $2 AND conversation_id = $3)
        INSERT INTO messaging.read_states AS r (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
        VALUES ($1, $2, $3, $4, $4, 0, $5)
        ON CONFLICT (account_id, conversation_id) DO UPDATE
            SET last_read_seq = GREATEST(r.last_read_seq, EXCLUDED.last_read_seq),
                seen_seq = GREATEST(r.seen_seq, EXCLUDED.seen_seq),
                updated_at = EXCLUDED.updated_at
        RETURNING COALESCE((SELECT seen_seq FROM previous), 0)
        """;

    // The account's open memberships in conversation id order from conversation_members_account_idx (keyset), each joined by primary key;
    // only those whose newest message is after the read position (the row's, else where the membership started).
    private const string ListUnreadSql = """
        SELECT c.id, c.kind, c.last_message_seq, COALESCE(r.seen_seq, 0)
        FROM messaging.conversation_members m
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        LEFT JOIN messaging.read_states r ON r.account_id = m.account_id AND r.conversation_id = m.conversation_id
        WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL AND m.conversation_id > $3
            AND c.kind <> 'thread'
            AND c.last_message_seq > COALESCE(r.last_read_seq, m.joined_seq)
        ORDER BY m.conversation_id
        LIMIT $4
        """;

    // Explicit (the version is bumped; a new row starts at 1, one past the 0 of a missing row), but never backwards: a concurrent
    // automatic read that went further stays.
    private const string MarkReadSql = """
        INSERT INTO messaging.read_states AS r (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
        SELECT $1, $2, t.conversation_id, t.seq, t.seq, 1, $5
        FROM unnest($3::uuid[], $4::bigint[]) AS t(conversation_id, seq)
        ON CONFLICT (account_id, conversation_id) DO UPDATE
            SET last_read_seq = GREATEST(r.last_read_seq, EXCLUDED.last_read_seq),
                seen_seq = GREATEST(r.seen_seq, EXCLUDED.seen_seq),
                version = r.version + 1,
                updated_at = EXCLUDED.updated_at
        RETURNING r.conversation_id, r.last_read_seq, r.version
        """;

    // One grouped statement for all ranges: per range a backward index-only scan of messages_unread_idx, at most 1,000 rows (a hint for
    // live clients; GET .../seen reads the rows), then the newest message per author other than the reader.
    private const string SeenAuthorsSql = """
        SELECT t.conversation_id, x.author_account_id, max(x.seq)
        FROM unnest($2::uuid[], $3::bigint[], $4::bigint[]) AS t(conversation_id, after_seq, up_to_seq)
        CROSS JOIN LATERAL (
            SELECT m.author_account_id, m.seq FROM messaging.messages m
            WHERE m.conversation_id = t.conversation_id AND m.seq > t.after_seq AND m.seq <= t.up_to_seq AND m.deleted_at IS NULL
            ORDER BY m.seq DESC
            LIMIT 1000) AS x
        WHERE x.author_account_id <> $1
        GROUP BY t.conversation_id, x.author_account_id
        """;

    private const string FindSeenTargetSql = """
        SELECT conversation_id, author_account_id, seq, deleted_at IS NOT NULL FROM messaging.messages WHERE id = $1
        """;

    // read_states_seen_idx (conversation_id, seen_seq) INCLUDE (account_id, org_id): an index-only range scan.
    private const string CountSeenSql = """
        SELECT count(*)::integer FROM messaging.read_states
        WHERE conversation_id = $1 AND seen_seq >= $2 AND account_id <> $3
        """;

    private const string ListSeenSql = """
        SELECT account_id FROM messaging.read_states
        WHERE conversation_id = $1 AND seen_seq >= $2 AND account_id <> $3
        ORDER BY account_id
        LIMIT $4
        """;

    public async Task<ReadState?> LockAsync(Guid accountId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new ReadState(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)) : null;
    }

    public async Task<long> DefaultLastReadSeqAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DefaultSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> InsertAsync(Guid organizationId, Guid accountId, Guid conversationId, ReadState state, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var command = new NpgsqlCommand(InsertSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = state.LastReadSeq });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = state.SeenSeq });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = state.Version });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task UpdateAsync(Guid accountId, Guid conversationId, ReadState state, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        await using var command = new NpgsqlCommand(UpdateSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = state.LastReadSeq });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = state.SeenSeq });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = state.Version });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> AdvanceOnSendAsync(Guid organizationId, Guid accountId, Guid conversationId, long seq, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AdvanceOnSendSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = seq });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<UnreadMembership>> ListUnreadMembershipsAsync(Guid organizationId, Guid accountId, Guid after, int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListUnreadSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = after });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<UnreadMembership>(Math.Min(count, 1000));
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new UnreadMembership(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
        }

        return found;
    }

    public async Task<IReadOnlyList<MarkedRead>> MarkReadAsync(
        Guid organizationId, Guid accountId, IReadOnlyList<UnreadMembership> conversations, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversations);
        await using var command = new NpgsqlCommand(MarkReadSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversations.Select(conversation => conversation.ConversationId)] });
        command.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = [.. conversations.Select(conversation => conversation.LastMessageSeq)] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var marked = new List<MarkedRead>(conversations.Count);
        while (await reader.ReadAsync(cancellationToken))
        {
            marked.Add(new MarkedRead(reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        return marked;
    }

    public async Task<IReadOnlyList<SeenAuthor>> SeenAuthorsAsync(Guid readerAccountId, IReadOnlyList<SeenAdvance> advances, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(advances);
        await using var command = new NpgsqlCommand(SeenAuthorsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. advances.Select(advance => advance.ConversationId)] });
        command.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = [.. advances.Select(advance => advance.AfterSeq)] });
        command.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = [.. advances.Select(advance => advance.UpToSeq)] });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var authors = new List<SeenAuthor>();
        while (await reader.ReadAsync(cancellationToken))
        {
            authors.Add(new SeenAuthor(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2)));
        }

        return authors;
    }

    public async Task<SeenTarget?> FindSeenTargetAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindSeenTargetSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new SeenTarget(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetBoolean(3))
            : null;
    }

    public async Task<int> CountSeenAsync(Guid conversationId, long seq, Guid authorAccountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountSeenSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = seq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = authorAccountId });
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<Guid>> ListSeenAsync(Guid conversationId, long seq, Guid authorAccountId, int max, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListSeenSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = seq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = authorAccountId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = max });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var accounts = new List<Guid>(max);
        while (await reader.ReadAsync(cancellationToken))
        {
            accounts.Add(reader.GetGuid(0));
        }

        return accounts;
    }
}
