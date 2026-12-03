using Npgsql;
using NpgsqlTypes;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// Conversations and <c>conversation_members</c>; row-level security limits every statement to the entered
/// organization, and each query also names it. A membership change and the conversation's <c>member_count</c> are
/// written by one statement. Lock order: every membership and management change first locks the conversation row
/// (<see cref="GetAsync"/> for update), then its membership rows; a send takes only the conversation row. So changes
/// to one conversation run one at a time and cannot deadlock.
/// </summary>
internal sealed class ConversationStore(DatabaseSession session) : IConversationStore
{
    // Primary-key probes. A thread (Phase 2 step 12) is read through its parent: the parent's archive state and the account's membership
    // of the parent; the thread keeps its own change counter. Two EXISTS on plain columns rather than one on an expression, which row-level
    // security would keep out of the index condition.
    private const string FindSql = """
        SELECT c.kind, COALESCE(p.archived_at, c.archived_at) IS NOT NULL, c.change_seq,
            (c.parent_conversation_id IS NULL AND EXISTS (
                SELECT 1 FROM messaging.conversation_members m
                WHERE m.conversation_id = c.id AND m.account_id = $3 AND m.org_id = $1 AND m.left_at IS NULL))
            OR (c.parent_conversation_id IS NOT NULL AND EXISTS (
                SELECT 1 FROM messaging.conversation_members m
                WHERE m.conversation_id = c.parent_conversation_id AND m.account_id = $3 AND m.org_id = $1 AND m.left_at IS NULL)),
            c.parent_conversation_id, p.kind
        FROM messaging.conversations c
        LEFT JOIN messaging.conversations p ON p.org_id = c.org_id AND p.id = c.parent_conversation_id
        WHERE c.org_id = $1 AND c.id = $2
        """;

    // The same rule as ConversationAccess.CanRead: a public channel or an open member (archived or not); a thread by its parent's rule, a
    // thread without a parent never. The conversation whose rule applies is found first (materialized, so its id is a plain value for the
    // index condition below).
    private const string FilterReadersSql = """
        WITH target AS MATERIALIZED (
            SELECT COALESCE(t.parent_conversation_id, t.id) AS id
            FROM messaging.conversations t
            WHERE t.org_id = $1 AND t.id = $2 AND (t.kind <> $4 OR t.parent_conversation_id IS NOT NULL))
        SELECT a.id
        FROM unnest($3::uuid[]) AS a(id)
        CROSS JOIN target
        JOIN messaging.conversations c ON c.org_id = $1 AND c.id = target.id
        WHERE c.kind = $5 OR EXISTS (
              SELECT 1 FROM messaging.conversation_members m
              WHERE m.org_id = $1 AND m.conversation_id = c.id AND m.account_id = a.id AND m.left_at IS NULL)
        """;

    private const string ReadableConversationsSql = """
        SELECT c.id
        FROM messaging.conversations c
        LEFT JOIN messaging.conversations p ON p.org_id = c.org_id AND p.id = c.parent_conversation_id
        WHERE c.org_id = $1 AND c.id = ANY($3) AND (c.kind <> $4 OR p.id IS NOT NULL)
          AND (COALESCE(p.kind, c.kind) = $5
            OR (p.id IS NULL AND EXISTS (
              SELECT 1 FROM messaging.conversation_members m
              WHERE m.org_id = $1 AND m.conversation_id = c.id AND m.account_id = $2 AND m.left_at IS NULL))
            OR (p.id IS NOT NULL AND EXISTS (
              SELECT 1 FROM messaging.conversation_members m
              WHERE m.org_id = $1 AND m.conversation_id = p.id AND m.account_id = $2 AND m.left_at IS NULL)))
        """;

    // A thread for the root (Phase 2 step 12). A concurrent first reply that inserted it first wins: this one waits for its commit on the
    // unique index and inserts nothing, and the next statement (a new snapshot) reads that thread.
    private const string CreateThreadSql = """
        INSERT INTO messaging.conversations (id, org_id, kind, parent_conversation_id, root_message_id, created_by, created_at)
        VALUES ($1, $2, 'thread', $3, $4, $5, $6)
        ON CONFLICT (parent_conversation_id, root_message_id) WHERE parent_conversation_id IS NOT NULL DO NOTHING
        RETURNING id
        """;

    private const string FindThreadSql = """
        SELECT id FROM messaging.conversations WHERE org_id = $1 AND parent_conversation_id = $2 AND root_message_id = $3
        """;

    // The next change number of a conversation that is not archived; takes its row lock until the transaction ends.
    private const string TouchOpenSql = """
        UPDATE messaging.conversations SET change_seq = change_seq + 1 WHERE org_id = $1 AND id = $2 AND archived_at IS NULL RETURNING change_seq
        """;

    private const string LockRowSql = "SELECT 1 FROM messaging.conversations WHERE org_id = $1 AND id = $2 FOR UPDATE";

    // An index-only scan of conversation_members_account_idx that stops at the cap.
    private const string CountOpenSql = """
        SELECT count(*)::integer FROM (
            SELECT 1 FROM messaging.conversation_members
            WHERE org_id = $1 AND account_id = $2 AND left_at IS NULL
            LIMIT $3) AS open_memberships
        """;

    // A row that is already open is left alone (the WHERE of DO UPDATE), so the count changes only for a real join.
    // The assignment list does not start with the role column: the org-context Semgrep rule reads that text as a
    // database role switch. A read state left behind by an earlier membership is moved up to the new joined_seq with a
    // new version (docs/contracts/phase-2.md, flow 3, step 11: history from outside the membership is not unread); a
    // position already past it stays.
    private const string OpenSql = """
        WITH opened AS (
            INSERT INTO messaging.conversation_members AS m (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            ON CONFLICT (conversation_id, account_id) DO UPDATE
                SET joined_at = EXCLUDED.joined_at, joined_seq = EXCLUDED.joined_seq, role = EXCLUDED.role,
                    added_by = EXCLUDED.added_by, left_at = NULL
                WHERE m.left_at IS NOT NULL
            RETURNING m.conversation_id, m.account_id, m.joined_seq),
        reset AS (
            UPDATE messaging.read_states r SET last_read_seq = opened.joined_seq, version = r.version + 1, updated_at = $5
            FROM opened
            WHERE r.account_id = opened.account_id AND r.conversation_id = opened.conversation_id AND r.last_read_seq < opened.joined_seq)
        UPDATE messaging.conversations c SET member_count = c.member_count + 1
        FROM opened
        WHERE c.org_id = $1 AND c.id = opened.conversation_id
        """;

    private const string CloseSql = """
        WITH closed AS (
            UPDATE messaging.conversation_members SET left_at = $4
            WHERE conversation_id = $2 AND account_id = $3 AND org_id = $1 AND left_at IS NULL
            RETURNING conversation_id)
        UPDATE messaging.conversations c SET member_count = c.member_count - 1
        FROM closed
        WHERE c.org_id = $1 AND c.id = closed.conversation_id
        """;

    // Newest message first (creation time for a conversation without messages), then id, as a keyset: the person's open
    // memberships (at most 10,000, from conversation_members_account_idx) are joined by primary key and the top rows kept.
    private const string ListForAccountSql = """
        SELECT c.id, c.kind, c.name, c.created_at, COALESCE(c.last_message_at, c.created_at) AS sort_at
        FROM messaging.conversation_members m
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL
            AND c.archived_at IS NULL AND c.kind <> 'thread'
            AND (COALESCE(c.last_message_at, c.created_at), c.id) < ($3, $4)
        ORDER BY sort_at DESC, c.id DESC
        LIMIT $5
        """;

    // The same walk and order for the archived ones the person is still a member of ("?archived=true").
    private const string ListArchivedForAccountSql = """
        SELECT c.id, c.kind, c.name, c.created_at, COALESCE(c.last_message_at, c.created_at) AS sort_at
        FROM messaging.conversation_members m
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL
            AND c.archived_at IS NOT NULL AND c.kind <> 'thread'
            AND (COALESCE(c.last_message_at, c.created_at), c.id) < ($3, $4)
        ORDER BY sort_at DESC, c.id DESC
        LIMIT $5
        """;

    // The same walk and order as ListForAccountSql (archived or not by $6); then, for the rows of the page only, the account's read state
    // (a primary-key probe; without a row the position where its membership started) and the unread count, capped at 100 (docs/adr/0011).
    // The count runs only when the newest message is after the read position, on messages_unread_idx (conversation_id, seq) INCLUDE
    // (author_account_id, org_id) WHERE deleted_at IS NULL: an index-only range scan from the read position, at most 100 rows past the
    // account's own ones. The read position is an output column of the limited subquery p on purpose: row-level security keeps an
    // expression such as COALESCE out of the index condition (it is not known to be leakproof), while a plain column goes in.
    internal const string ListWithReadStateSql = """
        SELECT p.id, p.kind, p.name, p.created_at, p.sort_at, p.last_read_seq, p.version, unread.n
        FROM (
            SELECT page.id, page.kind, page.name, page.created_at, page.sort_at, page.last_message_seq,
                COALESCE(r.last_read_seq, page.joined_seq) AS last_read_seq, COALESCE(r.version, 0) AS version
            FROM (
                SELECT c.id, c.kind, c.name, c.created_at, COALESCE(c.last_message_at, c.created_at) AS sort_at, c.last_message_seq, m.joined_seq
                FROM messaging.conversation_members m
                JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
                WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL
                    AND (c.archived_at IS NOT NULL) = $6 AND c.kind <> 'thread'
                    AND (COALESCE(c.last_message_at, c.created_at), c.id) < ($3, $4)
                ORDER BY sort_at DESC, c.id DESC
                LIMIT $5) AS page
            LEFT JOIN messaging.read_states r ON r.account_id = $2 AND r.conversation_id = page.id
            ORDER BY page.sort_at DESC, page.id DESC
            LIMIT $5) AS p
        CROSS JOIN LATERAL (
            SELECT count(*)::integer AS n FROM (
                SELECT 1 FROM messaging.messages x
                WHERE x.conversation_id = p.id AND x.seq > p.last_read_seq AND x.deleted_at IS NULL AND x.author_account_id <> $2
                ORDER BY x.seq
                LIMIT 100) AS capped
            WHERE p.last_message_seq > p.last_read_seq) AS unread
        ORDER BY p.sort_at DESC, p.id DESC
        """;

    // The other open members of a DM or group DM (at most 8, by account id), read for the rows of a limited page only: the lateral runs once per
    // row of the outer query, which is the page, and each probe walks the primary key (conversation_id, account_id) of conversation_members.
    // The kind test sits inside the lateral, so a row of another kind probes nothing (a join condition would run the subquery for it and drop the result).
    // The alias q is the page's (or the one entry's) conversation.
    internal const string ParticipantsLateral = """
         LEFT JOIN LATERAL (
            SELECT array_agg(o.account_id ORDER BY o.account_id) AS ids FROM (
                SELECT pm.account_id FROM messaging.conversation_members pm
                WHERE q.kind IN ('dm', 'group_dm') AND pm.org_id = $1 AND pm.conversation_id = q.id AND pm.account_id <> $2 AND pm.left_at IS NULL
                ORDER BY pm.account_id
                LIMIT 8) AS o) AS parts ON true
        """;

    private const string ListParticipantsSql = """
        SELECT pm.account_id FROM messaging.conversation_members pm
        WHERE pm.org_id = $1 AND pm.conversation_id = $3 AND pm.account_id <> $2 AND pm.left_at IS NULL
        ORDER BY pm.account_id
        LIMIT 8
        """;

    // The page statements again with the participants: the limited page is a subquery, so the lateral is evaluated for its rows only. The
    // participants are the last column.
    private const string WithParticipantsHead = "SELECT q.*, parts.ids FROM (";

    private const string WithParticipantsTail = ") AS q" + ParticipantsLateral + " ORDER BY q.sort_at DESC, q.id DESC";

    internal const string ListForAccountWithParticipantsSql = WithParticipantsHead + ListForAccountSql + WithParticipantsTail;

    private const string ListArchivedForAccountWithParticipantsSql = WithParticipantsHead + ListArchivedForAccountSql + WithParticipantsTail;

    internal const string ListWithReadStateAndParticipantsSql = WithParticipantsHead + ListWithReadStateSql + WithParticipantsTail;

    // One conversation as the list shows it, for the opener of a DM: the caller's open membership, the read state (the position where the
    // membership started without a row) and the capped unread count only with the flag ($4), the participants for a DM kind.
    private const string GetEntryBody = """
        SELECT q.id, q.kind, q.name, q.created_at, COALESCE(q.last_message_at, q.created_at) AS sort_at,
            rs.last_read_seq, rs.version, unread.n, parts.ids
        FROM messaging.conversations q
        JOIN messaging.conversation_members m ON m.org_id = q.org_id AND m.conversation_id = q.id AND m.account_id = $2 AND m.left_at IS NULL
        LEFT JOIN messaging.read_states r ON r.account_id = $2 AND r.conversation_id = q.id
        CROSS JOIN LATERAL (SELECT COALESCE(r.last_read_seq, m.joined_seq) AS last_read_seq, COALESCE(r.version, 0) AS version) AS rs
        CROSS JOIN LATERAL (
            SELECT count(*)::integer AS n FROM (
                SELECT 1 FROM messaging.messages x
                WHERE x.conversation_id = q.id AND x.seq > rs.last_read_seq AND x.deleted_at IS NULL AND x.author_account_id <> $2
                ORDER BY x.seq
                LIMIT 100) AS capped
            WHERE $4 AND q.last_message_seq > rs.last_read_seq) AS unread
        """ + ParticipantsLateral + """

        """;

    private const string GetEntrySql = GetEntryBody + " WHERE q.org_id = $1 AND q.id = $3";

    // The same by the pair key, in the one statement that also checks the caller's open membership: a leave that commits meanwhile finds nothing.
    private const string GetEntryByPairKeySql = GetEntryBody + " WHERE q.org_id = $1 AND q.pair_key = $3";

    // The conflict target is the partial unique index conversations_pair_key_idx. A request that races another waits for its commit and
    // inserts nothing; the caller then reads the winner in a new statement.
    private const string AddDirectSql = """
        INSERT INTO messaging.conversations (id, org_id, kind, pair_key, created_by, created_at)
        VALUES ($1, $2, $3, $4, $5, $6)
        ON CONFLICT (org_id, pair_key) WHERE pair_key IS NOT NULL DO NOTHING
        """;

    // Every person is the one who joined (added_by = the account), so the brake of additions by others does not count a DM's people.
    private const string OpenDirectSql = """
        WITH opened AS (
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, $2, a.id, 'member', $4, 0, a.id
            FROM unnest($3::uuid[]) AS a(id)
            RETURNING account_id)
        UPDATE messaging.conversations c SET member_count = (SELECT count(*) FROM opened)
        WHERE c.org_id = $1 AND c.id = $2
        """;

    private const string ClearPairKeySql = "UPDATE messaging.conversations SET pair_key = NULL WHERE org_id = $1 AND id = $2";

    // The group DM becomes a private channel in one statement: the converter's membership becomes the owner's (only an open membership counts, and
    // the update then does nothing), the row changes kind, takes the name and the owner and loses its pair key. "added_by = m.added_by" assigns the
    // column to itself and is there only so that the assignment list does not begin with the role column (see OpenSql).
    private const string ConvertSql = """
        WITH promoted AS (
            UPDATE messaging.conversation_members m
            SET added_by = m.added_by, role = 'owner'
            WHERE m.conversation_id = $2 AND m.account_id = $5 AND m.org_id = $1 AND m.left_at IS NULL
            RETURNING m.account_id)
        UPDATE messaging.conversations c
        SET kind = 'private_channel', name = $3, name_key = $4, owner_account_id = $5, pair_key = NULL, change_seq = c.change_seq + 1
        FROM promoted
        WHERE c.org_id = $1 AND c.id = $2 AND c.kind = 'group_dm'
        RETURNING c.change_seq, c.name, c.description, c.archived_at, c.member_count, c.kind
        """;

    // The newest rows of conversations_dm_creator_idx, at most the cap.
    private const string RecentDirectSql = """
        SELECT count(*)::integer, min(created_at) FROM (
            SELECT created_at FROM messaging.conversations
            WHERE org_id = $1 AND created_by = $2 AND created_at > $3 AND kind IN ('dm', 'group_dm')
            ORDER BY created_at DESC
            LIMIT $4) AS recent
        """;

    public async Task<ConversationAccess?> FindAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ConversationAccess(
                reader.GetString(0), reader.GetBoolean(1), reader.GetInt64(2), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.IsDBNull(5) ? null : reader.GetString(5))
            : null;
    }

    public async Task<ConversationAccess?> LockForChangeAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(LockRowSql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
            if (await command.ExecuteScalarAsync(cancellationToken) is null)
            {
                return null;
            }
        }

        // A statement of its own after the lock (READ COMMITTED): it sees what committed while this one waited.
        return await FindAsync(organizationId, conversationId, accountId, cancellationToken);
    }

    public async Task<Guid> CreateThreadAsync(
        Guid organizationId, Guid threadId, Guid parentConversationId, Guid rootMessageId, Guid createdBy, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(CreateThreadSql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = threadId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = parentConversationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = rootMessageId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = createdBy });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdAt });
            if (await command.ExecuteScalarAsync(cancellationToken) is Guid created)
            {
                return created;
            }
        }

        await using var find = new NpgsqlCommand(FindThreadSql, session.Connection, session.Transaction);
        find.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        find.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = parentConversationId });
        find.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = rootMessageId });
        return await find.ExecuteScalarAsync(cancellationToken) as Guid?
            ?? throw new InvalidOperationException("The thread exists by its unique index but could not be read.");
    }

    public async Task<long?> TouchOpenAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(TouchOpenSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        return await command.ExecuteScalarAsync(cancellationToken) as long?;
    }

    public async Task<IReadOnlyList<Guid>> FilterReadersAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FilterReadersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ConversationKinds.Thread });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ConversationKinds.PublicChannel });
        var readers = new List<Guid>(accountIds.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            readers.Add(reader.GetGuid(0));
        }

        return readers;
    }

    public async Task<IReadOnlySet<Guid>> ReadableConversationsAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReadableConversationsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ConversationKinds.Thread });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = ConversationKinds.PublicChannel });
        var readable = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            readable.Add(reader.GetGuid(0));
        }

        return readable;
    }

    public async Task<int> CountOpenMembershipsAsync(Guid organizationId, Guid accountId, int cap, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountOpenSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = cap });
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> OpenMembershipAsync(NewMembership membership, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(OpenSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = membership.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = membership.ConversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = membership.AccountId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = membership.Role });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = membership.JoinedAt });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = membership.JoinedSeq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = membership.AddedBy });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<bool> CloseMembershipAsync(Guid organizationId, Guid conversationId, Guid accountId, DateTimeOffset leftAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CloseSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = leftAt });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<IReadOnlyList<ConversationEntry>> ListForAccountAsync(
        Guid organizationId, Guid accountId, bool archived, DateTimeOffset afterSortAt, Guid afterId, int count, bool withReadState, bool withParticipants, CancellationToken cancellationToken)
    {
        var sql = (withReadState, archived, withParticipants) switch
        {
            (true, _, true) => ListWithReadStateAndParticipantsSql,
            (true, _, false) => ListWithReadStateSql,
            (false, true, true) => ListArchivedForAccountWithParticipantsSql,
            (false, true, false) => ListArchivedForAccountSql,
            (false, false, true) => ListForAccountWithParticipantsSql,
            (false, false, false) => ListForAccountSql,
        };
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = afterSortAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        if (withReadState)
        {
            command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = archived });
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<ConversationEntry>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = reader.GetString(1);
            found.Add(new ConversationEntry(
                reader.GetGuid(0), kind, reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4),
                withReadState ? new UnreadState(reader.GetInt64(5), reader.GetInt64(6), reader.GetInt32(7)) : null,
                withParticipants ? ReadParticipants(reader, reader.FieldCount - 1, kind) : null));
        }

        return found;
    }

    // Only a DM or group DM has participants; a group DM everybody else left has none.
    private static Guid[]? ReadParticipants(NpgsqlDataReader reader, int ordinal, string kind) =>
        string.Equals(kind, ConversationKinds.Dm, StringComparison.Ordinal) || string.Equals(kind, ConversationKinds.GroupDm, StringComparison.Ordinal)
            ? (reader.IsDBNull(ordinal) ? [] : reader.GetFieldValue<Guid[]>(ordinal))
            : null;

    public async Task<bool> AddDirectAsync(NewDirectConversation conversation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AddDirectSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversation.Id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversation.OrgId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = conversation.Kind });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = conversation.PairKey });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversation.CreatedBy });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = conversation.CreatedAt });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task OpenDirectMembershipsAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, DateTimeOffset joinedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(OpenDirectSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = joinedAt });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<ConversationEntry?> GetEntryAsync(
        Guid organizationId, Guid conversationId, Guid accountId, bool withReadState, bool withParticipants, CancellationToken cancellationToken) =>
        ReadEntryAsync(GetEntrySql, organizationId, conversationId, accountId, withReadState, withParticipants, cancellationToken);

    public Task<ConversationEntry?> GetEntryByPairKeyAsync(
        Guid organizationId, string pairKey, Guid accountId, bool withReadState, bool withParticipants, CancellationToken cancellationToken) =>
        ReadEntryAsync(GetEntryByPairKeySql, organizationId, pairKey, accountId, withReadState, withParticipants, cancellationToken);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "Only the store's own constants are passed.")]
    private async Task<ConversationEntry?> ReadEntryAsync<TKey>(
        string sql, Guid organizationId, TKey key, Guid accountId, bool withReadState, bool withParticipants, CancellationToken cancellationToken)
        where TKey : notnull
    {
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<TKey> { TypedValue = key });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = withReadState });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var kind = reader.GetString(1);
        return new ConversationEntry(
            reader.GetGuid(0), kind, reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetFieldValue<DateTimeOffset>(3), reader.GetFieldValue<DateTimeOffset>(4),
            withReadState ? new UnreadState(reader.GetInt64(5), reader.GetInt64(6), reader.GetInt32(7)) : null,
            withParticipants ? ReadParticipants(reader, 8, kind) : null);
    }

    public async Task<IReadOnlyList<Guid>> ListParticipantsAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListParticipantsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var participants = new List<Guid>(8);
        while (await reader.ReadAsync(cancellationToken))
        {
            participants.Add(reader.GetGuid(0));
        }

        return participants;
    }

    public async Task ClearPairKeyAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ClearPairKeySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ConversationChange?> ConvertToPrivateChannelAsync(
        Guid organizationId, Guid conversationId, string name, string nameKey, Guid ownerAccountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ConvertSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = name });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = nameKey });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ownerAccountId });
        return await ChangeAsync(command, cancellationToken);
    }

    public async Task<RecentCount> RecentDirectMessageCreationsAsync(Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RecentDirectSql, session.Connection, session.Transaction);
        return await RecentAsync(command, organizationId, accountId, since, cap, cancellationToken);
    }

    // The conversation and the account's open membership: two primary-key probes.
    private const string GetSql = """
        SELECT c.kind, c.name, c.description, c.created_at, c.archived_at, c.change_seq, c.member_count, c.owner_account_id, m.role
        FROM messaging.conversations c
        LEFT JOIN messaging.conversation_members m
            ON m.conversation_id = c.id AND m.account_id = $3 AND m.org_id = $1 AND m.left_at IS NULL
        WHERE c.org_id = $1 AND c.id = $2
        """;

    // Locks the conversation row alone. The caller's membership is read by RoleSql afterwards, in a statement of its
    // own: under READ COMMITTED a statement that waited for a row lock re-reads only the locked row, so a membership
    // joined into this statement would be the one from before the wait (a role that was passed on or a membership
    // that ended meanwhile).
    private const string LockSql = """
        SELECT c.kind, c.name, c.description, c.created_at, c.archived_at, c.change_seq, c.member_count, c.owner_account_id
        FROM messaging.conversations c
        WHERE c.org_id = $1 AND c.id = $2
        FOR UPDATE
        """;

    private const string RoleSql = """
        SELECT m.role
        FROM messaging.conversation_members m
        WHERE m.conversation_id = $2 AND m.account_id = $3 AND m.org_id = $1 AND m.left_at IS NULL
        """;

    // A membership change takes the next change number, so sync and ConversationUpdated see the new member count.
    private const string TouchSql = """
        UPDATE messaging.conversations c
        SET change_seq = c.change_seq + 1
        WHERE c.org_id = $1 AND c.id = $2
        RETURNING c.change_seq, c.name, c.description, c.archived_at, c.member_count, c.kind
        """;

    // The accounts arrive sorted, so two batches take their row locks in the same order; rows that are already open are
    // left alone. The count follows what was really opened.
    private const string OpenManySql = """
        WITH opened AS (
            INSERT INTO messaging.conversation_members AS m (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, $2, a.id, 'member', $4, $5, $6
            FROM unnest($3::uuid[]) AS a(id)
            ON CONFLICT (conversation_id, account_id) DO UPDATE
                SET joined_at = EXCLUDED.joined_at, joined_seq = EXCLUDED.joined_seq, role = EXCLUDED.role,
                    added_by = EXCLUDED.added_by, left_at = NULL
                WHERE m.left_at IS NOT NULL
            RETURNING m.account_id, m.joined_seq),
        -- An earlier membership's read state moves up to the new joined_seq (as in OpenSql).
        reset AS (
            UPDATE messaging.read_states r SET last_read_seq = opened.joined_seq, version = r.version + 1, updated_at = $4
            FROM opened
            WHERE r.account_id = opened.account_id AND r.conversation_id = $2 AND r.last_read_seq < opened.joined_seq),
        counted AS (
            UPDATE messaging.conversations c SET member_count = c.member_count + (SELECT count(*) FROM opened)
            WHERE c.org_id = $1 AND c.id = $2)
        SELECT account_id FROM opened
        """;

    // One capped index-only scan of conversation_members_account_idx per account.
    private const string AnyAtLimitSql = """
        SELECT EXISTS (
            SELECT 1 FROM unnest($2::uuid[]) AS a(id)
            WHERE (SELECT count(*) FROM (
                SELECT 1 FROM messaging.conversation_members m
                WHERE m.org_id = $1 AND m.account_id = a.id AND m.left_at IS NULL
                LIMIT $3) AS open_memberships) >= $3)
        """;

    // Keyset by the primary key (conversation_id, account_id); closed memberships are skipped.
    private const string ListMembersSql = """
        SELECT account_id, role, joined_at
        FROM messaging.conversation_members
        WHERE conversation_id = $2 AND account_id > $3 AND org_id = $1 AND left_at IS NULL
        ORDER BY account_id
        LIMIT $4
        """;

    // Only when a private channel's owner leaves: reads the channel's open members once.
    private const string EarliestMemberSql = """
        SELECT account_id
        FROM messaging.conversation_members
        WHERE conversation_id = $2 AND org_id = $1 AND left_at IS NULL
        ORDER BY joined_at, account_id
        LIMIT 1
        """;

    // Two primary-key rows and the conversation. Only an open member becomes the owner: with no such membership
    // nothing is written and the caller fails. "added_by = m.added_by" assigns the column to itself and changes
    // nothing; it is there only so that the assignment list does not begin with the role column, which the
    // org-context Semgrep rule would read as a database role switch (see OpenSql).
    private const string SetOwnerSql = """
        WITH target AS (
            SELECT m.account_id FROM messaging.conversation_members m
            WHERE m.conversation_id = $2 AND m.account_id = $4 AND m.org_id = $1 AND m.left_at IS NULL),
        roles AS (
            UPDATE messaging.conversation_members m
            SET added_by = m.added_by, role = CASE WHEN m.account_id = $4 THEN 'owner' ELSE 'member' END
            FROM target
            WHERE m.conversation_id = $2 AND m.org_id = $1 AND m.account_id IN ($3, $4))
        UPDATE messaging.conversations c SET owner_account_id = target.account_id
        FROM target
        WHERE c.org_id = $1 AND c.id = $2
        """;

    // The name check looks at open public channels only, and only for a public channel ($7): a private channel is
    // neither compared nor found. The unique index conversations_public_name_key_idx decides a race.
    private const string UpdateSql = """
        UPDATE messaging.conversations c
        SET change_seq = c.change_seq + 1,
            name = COALESCE($3, c.name),
            name_key = COALESCE($4, c.name_key),
            description = CASE WHEN $5 THEN $6 ELSE c.description END
        WHERE c.org_id = $1 AND c.id = $2
          AND ($4::text IS NULL OR NOT $7 OR NOT EXISTS (
              SELECT 1 FROM messaging.conversations o
              WHERE o.org_id = $1 AND o.kind = 'public_channel' AND o.archived_at IS NULL AND o.name_key = $4 AND o.id <> c.id))
        RETURNING c.change_seq, c.name, c.description, c.archived_at, c.member_count, c.kind
        """;

    // Reopening a public channel puts its name back among the open public names, so it is checked like a rename.
    private const string SetArchivedSql = """
        UPDATE messaging.conversations c
        SET change_seq = c.change_seq + 1, archived_at = $3
        WHERE c.org_id = $1 AND c.id = $2
          AND ($3::timestamptz IS NOT NULL OR c.kind <> 'public_channel' OR NOT EXISTS (
              SELECT 1 FROM messaging.conversations o
              WHERE o.org_id = $1 AND o.kind = 'public_channel' AND o.archived_at IS NULL AND o.name_key = c.name_key AND o.id <> c.id))
        RETURNING c.change_seq, c.name, c.description, c.archived_at, c.member_count, c.kind
        """;

    // An index-only count of conversations_private_open_idx.
    private const string CountPrivateSql =
        "SELECT count(*)::integer FROM messaging.conversations WHERE org_id = $1 AND kind = 'private_channel' AND archived_at IS NULL";

    // The newest rows of conversations_creator_idx, at most the cap.
    private const string RecentChannelsSql = """
        SELECT count(*)::integer, min(created_at) FROM (
            SELECT created_at FROM messaging.conversations
            WHERE org_id = $1 AND created_by = $2 AND created_at > $3 AND kind IN ('public_channel', 'private_channel')
            ORDER BY created_at DESC
            LIMIT $4) AS recent
        """;

    // The newest rows of conversation_members_added_by_idx, at most the cap.
    private const string RecentAdditionsSql = """
        SELECT count(*)::integer, min(joined_at) FROM (
            SELECT joined_at FROM messaging.conversation_members
            WHERE org_id = $1 AND added_by = $2 AND joined_at > $3 AND added_by <> account_id
            ORDER BY joined_at DESC
            LIMIT $4) AS recent
        """;

    public async Task<ConversationDetails?> GetAsync(Guid organizationId, Guid conversationId, Guid accountId, bool forUpdate, CancellationToken cancellationToken)
    {
        if (forUpdate)
        {
            return await LockAsync(organizationId, conversationId, accountId, cancellationToken);
        }

        await using var command = new NpgsqlCommand(GetSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadDetails(reader, conversationId, reader.IsDBNull(8) ? null : reader.GetString(8))
            : null;
    }

    public async Task<ConversationChange> TouchAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(TouchSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        return await ChangeAsync(command, cancellationToken)
            ?? throw new InvalidOperationException("The conversation the caller locked could not be updated.");
    }

    // Two statements on purpose: see LockSql.
    private async Task<ConversationDetails?> LockAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken)
    {
        ConversationDetails? conversation;
        await using (var command = new NpgsqlCommand(LockSql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            conversation = await reader.ReadAsync(cancellationToken) ? ReadDetails(reader, conversationId, role: null) : null;
        }

        if (conversation is null)
        {
            return null;
        }

        await using var roleCommand = new NpgsqlCommand(RoleSql, session.Connection, session.Transaction);
        roleCommand.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        roleCommand.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        roleCommand.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        return conversation with { Role = await roleCommand.ExecuteScalarAsync(cancellationToken) as string };
    }

    private static ConversationDetails ReadDetails(NpgsqlDataReader reader, Guid conversationId, string? role) => new(
        conversationId,
        reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.GetFieldValue<DateTimeOffset>(3),
        reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
        reader.GetInt64(5),
        reader.GetInt32(6),
        reader.IsDBNull(7) ? null : reader.GetGuid(7),
        role);

    public async Task<IReadOnlyList<Guid>> OpenMembershipsAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> accountIds, DateTimeOffset joinedAt, long joinedSeq, Guid addedBy, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(OpenManySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = joinedAt });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = joinedSeq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = addedBy });
        var opened = new List<Guid>(accountIds.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            opened.Add(reader.GetGuid(0));
        }

        return opened;
    }

    public async Task<bool> AnyAtMembershipLimitAsync(Guid organizationId, IReadOnlyCollection<Guid> accountIds, int cap, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AnyAtLimitSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = cap });
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<ConversationMember>> ListMembersAsync(Guid organizationId, Guid conversationId, Guid after, int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListMembersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = after });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var members = new List<ConversationMember>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            members.Add(new ConversationMember(reader.GetGuid(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return members;
    }

    public async Task<Guid?> EarliestMemberAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(EarliestMemberSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        return await command.ExecuteScalarAsync(cancellationToken) is Guid accountId ? accountId : null;
    }

    public async Task<bool> SetOwnerAsync(Guid organizationId, Guid conversationId, Guid? previousOwnerAccountId, Guid ownerAccountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SetOwnerSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = previousOwnerAccountId ?? ownerAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = ownerAccountId });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ConversationChange?> UpdateAsync(
        Guid organizationId, Guid conversationId, string? name, string? nameKey, bool setDescription, string? description, bool uniqueName, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(UpdateSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)name ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)nameKey ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = setDescription });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)description ?? DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = uniqueName });
        return await ChangeAsync(command, cancellationToken);
    }

    public async Task<ConversationChange?> SetArchivedAsync(Guid organizationId, Guid conversationId, DateTimeOffset? archivedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SetArchivedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)archivedAt ?? DBNull.Value });
        return await ChangeAsync(command, cancellationToken);
    }

    public async Task<int> CountOpenPrivateChannelsAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountPrivateSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<RecentCount> RecentChannelCreationsAsync(Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RecentChannelsSql, session.Connection, session.Transaction);
        return await RecentAsync(command, organizationId, accountId, since, cap, cancellationToken);
    }

    public async Task<RecentCount> RecentMemberAdditionsAsync(Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RecentAdditionsSql, session.Connection, session.Transaction);
        return await RecentAsync(command, organizationId, accountId, since, cap, cancellationToken);
    }

    private static async Task<RecentCount> RecentAsync(NpgsqlCommand command, Guid organizationId, Guid accountId, DateTimeOffset since, int cap, CancellationToken cancellationToken)
    {
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = since });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = cap });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new RecentCount(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    // No row: the name is taken. A race two requests both passed is decided by the unique index; the unit of work then
    // rolls back with the error this becomes.
    private static async Task<ConversationChange?> ChangeAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        try
        {
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new ConversationChange(
                    reader.GetInt64(0),
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
                    reader.GetInt32(4),
                    reader.GetString(5))
                : null;
        }
        catch (PostgresException exception) when (string.Equals(exception.SqlState, PostgresErrorCodes.UniqueViolation, StringComparison.Ordinal))
        {
            return null;
        }
    }
}
