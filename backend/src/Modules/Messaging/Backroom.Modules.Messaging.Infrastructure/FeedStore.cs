using Npgsql;
using NpgsqlTypes;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Feed;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// The activity feed's tables and the reads of the feed writer, under row-level security; every statement names the organization. The
/// feed's row numbers come from <c>activity_cursors</c>: the cursor rows of one statement are locked in account order, so two writers
/// never wait for each other in a cycle, and a person's numbers follow commit order. Ids only; no statement reads message text.
/// </summary>
internal sealed class FeedStore(DatabaseSession session) : IFeedStore
{
    private const string AddPendingSql = """
        INSERT INTO messaging.feed_pending (org_id, event_id, created_at) VALUES ($1, $2, $3)
        ON CONFLICT (org_id, event_id) DO NOTHING
        """;

    private const string CompletePendingSql = "DELETE FROM messaging.feed_pending WHERE org_id = $1 AND event_id = $2";

    // message_mentions' primary key (message_id, account_id).
    private const string MentionedSql = """
        SELECT account_id FROM messaging.message_mentions WHERE org_id = $1 AND message_id = $2 ORDER BY account_id LIMIT 100
        """;

    // thread_followers_thread_idx, keyset on the account.
    private const string FollowersSql = """
        SELECT account_id FROM messaging.thread_followers
        WHERE org_id = $1 AND thread_id = $2 AND NOT unfollowed AND ($3::uuid IS NULL OR account_id > $3)
        ORDER BY account_id
        LIMIT $4
        """;

    private const string OpenMembersSql = """
        SELECT account_id FROM messaging.conversation_members
        WHERE org_id = $1 AND conversation_id = $2 AND left_at IS NULL
        ORDER BY account_id
        LIMIT $3
        """;

    private const string ConversationKindSql = "SELECT kind FROM messaging.conversations WHERE org_id = $1 AND id = $2";

    // The conversation whose readers see the message: a thread reply's parent.
    private const string FindMessageSql = """
        SELECT m.author_account_id, COALESCE(c.parent_conversation_id, c.id), m.deleted_at IS NOT NULL, m.conversation_id, m.seq
        FROM messaging.messages m
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        WHERE m.org_id = $1 AND m.id = $2
        """;

    // activity_message_idx.
    private const string AccountsWithRowSql = """
        SELECT DISTINCT account_id FROM messaging.activity
        WHERE org_id = $1 AND message_id = $2 AND account_id = ANY($3)
        """;

    // The cursor rows are locked by the insert, in account order; the row takes the number the cursor reached.
    private const string WriteSql = """
        WITH input AS (
            SELECT a.account_id, a.kind FROM unnest($2::uuid[], $3::text[]) AS a(account_id, kind)),
        cur AS (
            INSERT INTO messaging.activity_cursors AS c (org_id, account_id, last_seq)
            SELECT $1, account_id, 1 FROM input ORDER BY account_id
            ON CONFLICT (org_id, account_id) DO UPDATE SET last_seq = c.last_seq + 1
            RETURNING c.account_id, c.last_seq)
        INSERT INTO messaging.activity (org_id, account_id, seq, kind, conversation_id, message_id, actor_account_id, created_at)
        SELECT $1, cur.account_id, cur.last_seq, input.kind, $4, $5, $6, $7
        FROM cur JOIN input ON input.account_id = cur.account_id
        RETURNING account_id, seq, kind
        """;

    // A newer version wins; an equal or older one (a redelivery, an event that overtook another) changes nothing.
    private const string ApplyMentionSettingSql = """
        INSERT INTO messaging.mention_settings AS s (org_id, account_id, conversation_id, ignore_group_mentions, version)
        VALUES ($1, $2, $3, $4, $5)
        ON CONFLICT (org_id, account_id, conversation_id) DO UPDATE
            SET ignore_group_mentions = EXCLUDED.ignore_group_mentions, version = EXCLUDED.version
            WHERE s.version < EXCLUDED.version
        """;

    public async Task AddPendingAsync(Guid organizationId, Guid eventId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AddPendingSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = eventId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> CompletePendingAsync(Guid organizationId, Guid eventId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CompletePendingSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = eventId });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> MentionedAccountsAsync(Guid organizationId, Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MentionedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        return await ReadGuidsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> FollowersAsync(Guid organizationId, Guid threadId, Guid? afterAccountId, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FollowersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = threadId });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)afterAccountId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        return await ReadGuidsAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> OpenMembersAsync(Guid organizationId, Guid conversationId, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(OpenMembersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        return await ReadGuidsAsync(command, cancellationToken);
    }

    public async Task<string?> ConversationKindAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ConversationKindSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<EditedMessageInfo?> FindMessageAsync(Guid organizationId, Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindMessageSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new EditedMessageInfo(reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2), reader.GetGuid(3), reader.GetInt64(4))
            : null;
    }

    public async Task<IReadOnlySet<Guid>> AccountsWithRowForMessageAsync(
        Guid organizationId, Guid messageId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AccountsWithRowSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        return (await ReadGuidsAsync(command, cancellationToken)).ToHashSet();
    }

    public async Task<IReadOnlyList<WrittenFeedRow>> WriteAsync(
        Guid organizationId, IReadOnlyList<FeedEntry> entries, Guid? conversationId, Guid? messageId, Guid actorAccountId, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0)
        {
            return [];
        }

        await using var command = new NpgsqlCommand(WriteSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. entries.Select(entry => entry.AccountId)] });
        command.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = [.. entries.Select(entry => entry.Kind)] });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)conversationId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)messageId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = actorAccountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        var written = new List<WrittenFeedRow>(entries.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            written.Add(new WrittenFeedRow(reader.GetGuid(0), reader.GetInt64(1), reader.GetString(2)));
        }

        return written;
    }

    public async Task<bool> ApplyMentionSettingAsync(
        Guid organizationId, Guid accountId, Guid? conversationId, bool ignoreGroupMentions, long version, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ApplyMentionSettingSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)conversationId ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = ignoreGroupMentions });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task<IReadOnlyList<Guid>> ReadGuidsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var accounts = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            accounts.Add(reader.GetGuid(0));
        }

        return accounts;
    }
}
