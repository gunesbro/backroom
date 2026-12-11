using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Threads;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// <c>messaging.thread_followers</c> (primary key <c>(account_id, thread_id)</c>, a personal table) and the followed threads list, under
/// row-level security; every statement names the account it reads or writes.
/// </summary>
internal sealed class ThreadStore(DatabaseSession session) : IThreadStore
{
    // One statement for the replier, the root author and the mentioned people of a reply; only the replier undoes an explicit unfollow.
    private const string AddFollowersSql = """
        INSERT INTO messaging.thread_followers AS f (org_id, account_id, thread_id, unfollowed, updated_at)
        SELECT $1, a.id, $2, false, $4 FROM unnest($3::uuid[]) AS a(id)
        ON CONFLICT (account_id, thread_id) DO UPDATE SET unfollowed = false, updated_at = EXCLUDED.updated_at
            WHERE f.unfollowed AND f.account_id = $5
        """;

    private const string SetFollowingSql = """
        INSERT INTO messaging.thread_followers AS f (org_id, account_id, thread_id, unfollowed, updated_at)
        VALUES ($1, $2, $3, $4, $5)
        ON CONFLICT (account_id, thread_id) DO UPDATE SET unfollowed = EXCLUDED.unfollowed, updated_at = EXCLUDED.updated_at
            WHERE f.unfollowed <> EXCLUDED.unfollowed
        """;

    // The account's follower rows (the primary key's account prefix), each thread and its parent joined by primary key, and the parent's
    // read rule (a public channel, or an open membership of the parent) in the same statement, so a thread the account cannot read now never
    // appears and never counts. Then, for the rows of the page only, the root's reply count (a primary-key probe), the read state (no row is
    // position 0: a thread has no membership) and the unread count capped at 100 on messages_unread_idx, as in the conversation list: the
    // read position is an output column of the limited subquery so that it goes into the index condition under row-level security.
    // Under a plan limit ($7, the visible-from moment; docs/contracts/phase-2.md, flow 12) replies count by the thread's own time: a thread whose newest reply is
    // older than the moment has nothing visible and is left out (a time test on the thread row, no probe); for the rows of the page the thread's boundary
    // (one probe) starts the unread count at GREATEST(position, boundary - 1), and the root's own boundary in its parent (one more probe) says whether the
    // root is hidden (root_hidden: the client shows the placeholder). Without a limit the statement has neither probe.
    // The time test relies on the thread row's last_message_at being its newest reply's created_at (both set from the same clock reading in the reply's
    // transaction). A deleted newest reply keeps the time, so such a thread stays listed; its count is then 0 and an unread-only page drops it
    // (ThreadService.WithoutPhantoms).
    internal static readonly string ListFollowedSql = FollowedSql(limited: false);

    internal static readonly string ListFollowedLimitedSql = FollowedSql(limited: true);

    private static string FollowedSql(bool limited) => """
        SELECT p.thread_id, p.parent_id, p.root_message_id, root.reply_count, p.last_reply_at, p.last_read_seq, p.version, unread.n,
        """ + (limited ? " root.seq < " + HistoryBoundarySql.VisibleFromSeq("rp", 7) : " false") + """
         AS root_hidden
        FROM (
            SELECT t.id, t.id AS thread_id, t.parent_conversation_id AS parent_id, t.root_message_id,
                t.last_message_at AS last_reply_at, t.last_message_seq,
                COALESCE(r.last_read_seq, 0) AS last_read_seq, COALESCE(r.version, 0) AS version
            FROM messaging.thread_followers f
            JOIN messaging.conversations t ON t.org_id = f.org_id AND t.id = f.thread_id
            JOIN messaging.conversations parent ON parent.org_id = t.org_id AND parent.id = t.parent_conversation_id
            LEFT JOIN messaging.read_states r ON r.account_id = f.account_id AND r.conversation_id = t.id
            WHERE f.org_id = $1 AND f.account_id = $2 AND NOT f.unfollowed AND t.last_message_at IS NOT NULL
                AND (parent.kind = 'public_channel' OR EXISTS (
                    SELECT 1 FROM messaging.conversation_members m
                    WHERE m.org_id = $1 AND m.conversation_id = parent.id AND m.account_id = $2 AND m.left_at IS NULL))
                -- unread=true: the same rows the count below counts (replies after the position, not deleted, not the person's own), one
                -- probe each; two branches on plain columns so the position stays in the index condition under row-level security.
                AND (NOT $6 OR (t.last_message_seq > COALESCE(r.last_read_seq, 0) AND (
                    (r.account_id IS NULL AND EXISTS (
                        SELECT 1 FROM messaging.messages x
                        WHERE x.conversation_id = t.id AND x.seq > 0 AND x.deleted_at IS NULL AND x.author_account_id <> $2))
                    OR (r.account_id IS NOT NULL AND EXISTS (
                        SELECT 1 FROM messaging.messages x
                        WHERE x.conversation_id = t.id AND x.seq > r.last_read_seq AND x.deleted_at IS NULL AND x.author_account_id <> $2)))))
                AND (t.last_message_at, t.id) < ($3, $4)
        """ + (limited ? " AND t.last_message_at >= $7" : string.Empty) + """

            ORDER BY t.last_message_at DESC, t.id DESC
            LIMIT $5) AS p
        JOIN messaging.messages root ON root.id = p.root_message_id
        """ + (limited ? " JOIN messaging.conversations rp ON rp.id = p.parent_id" : string.Empty)
        + HistoryBoundarySql.BoundLateral("p", "p.last_read_seq", 7, limited) + """

        CROSS JOIN LATERAL (
            SELECT count(*)::integer AS n FROM (
                SELECT 1 FROM messaging.messages x
                WHERE x.conversation_id = p.thread_id AND x.seq > bnd.count_from AND x.deleted_at IS NULL AND x.author_account_id <> $2
                ORDER BY x.seq
                LIMIT 100) AS capped
            WHERE p.last_message_seq > bnd.count_from) AS unread
        ORDER BY p.last_reply_at DESC, p.thread_id DESC
        """;

    public async Task AddFollowersAsync(
        Guid organizationId, Guid threadId, IReadOnlyList<Guid> accountIds, Guid replierAccountId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        await using var command = new NpgsqlCommand(AddFollowersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = threadId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = replierAccountId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task SetFollowingAsync(Guid organizationId, Guid accountId, Guid threadId, bool following, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SetFollowingSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = threadId });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = !following });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "One of the class's fixed statements; every value is a parameter.")]
    public async Task<IReadOnlyList<FollowedThread>> ListFollowedAsync(
        Guid organizationId, Guid accountId, DateTimeOffset beforeAt, Guid beforeId, int count, bool unreadOnly, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(visibleFrom is null ? ListFollowedSql : ListFollowedLimitedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = beforeAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = beforeId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = unreadOnly });
        if (visibleFrom is { } from)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = from });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<FollowedThread>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new FollowedThread(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3), reader.GetFieldValue<DateTimeOffset>(4),
                new UnreadState(reader.GetInt64(5), reader.GetInt64(6), reader.GetInt32(7)), reader.GetBoolean(8)));
        }

        return found;
    }
}
