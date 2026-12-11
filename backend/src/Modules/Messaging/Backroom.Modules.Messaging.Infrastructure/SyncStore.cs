using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.History;
using Backroom.Modules.Messaging.Application.Sync;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// The reads of sync (docs/contracts/phase-2.md, "Server details (step 14)"), under row-level security; every statement names the organization and
/// the account. All are bounded and run on an index: <c>activity</c>'s primary key, <c>conversation_members_account_idx</c>, the read state's primary
/// key, <c>messages_unread_idx</c>, <c>message_mentions_account_idx</c> and <c>feed_pending_created_idx</c>. Ids and numbers only; the one name is a
/// conversation's own, for the snapshot's items.
/// </summary>
internal sealed class SyncStore(DatabaseSession session) : ISyncStore
{
    // The cursor row (activity_cursors' primary key) and the lowest stored number (the first entry of activity's primary key).
    internal const string PositionSql = """
        SELECT COALESCE((SELECT c.last_seq FROM messaging.activity_cursors c WHERE c.org_id = $1 AND c.account_id = $2), 0),
               (SELECT min(a.seq) FROM messaging.activity a WHERE a.org_id = $1 AND a.account_id = $2)
        """;

    internal const string ListActivitySql = """
        SELECT a.seq, a.kind, a.conversation_id, a.message_id, a.actor_account_id, a.created_at
        FROM messaging.activity a
        WHERE a.org_id = $1 AND a.account_id = $2 AND a.seq > $3
        ORDER BY a.seq
        LIMIT $4
        """;

    // The same rows under a plan limit ($5, the visible-from moment; docs/contracts/phase-2.md, flow 12): each row says whether the message it points to lies
    // below its own conversation's boundary (hidden rows are left out by the caller, after the gap check, which needs every number). The messages are read by
    // primary key and the boundary is probed once per distinct conversation among them.
    internal static readonly string ListActivityLimitedSql = """
        WITH feed AS MATERIALIZED (
            SELECT a.seq, a.kind, a.conversation_id, a.message_id, a.actor_account_id, a.created_at, x.conversation_id AS own_id, x.seq AS message_seq
            FROM messaging.activity a
            LEFT JOIN messaging.messages x ON x.id = a.message_id
            WHERE a.org_id = $1 AND a.account_id = $2 AND a.seq > $3
            ORDER BY a.seq
            LIMIT $4),
        bounds AS MATERIALIZED (
            SELECT bc.id,
        """ + HistoryBoundarySql.VisibleFromSeq("bc", 5) + """
         AS vfs
            FROM messaging.conversations bc
            WHERE bc.id IN (SELECT DISTINCT r.own_id FROM feed r WHERE r.own_id IS NOT NULL))
        SELECT r.seq, r.kind, r.conversation_id, r.message_id, r.actor_account_id, r.created_at, COALESCE(r.message_seq < b.vfs, false)
        FROM feed r
        LEFT JOIN bounds b ON b.id = r.own_id
        ORDER BY r.seq
        """;

    private const string OpenMembershipsAmongSql = """
        SELECT m.conversation_id FROM messaging.conversation_members m
        WHERE m.org_id = $1 AND m.account_id = $2 AND m.conversation_id = ANY($3) AND m.left_at IS NULL
        """;

    // The person's open memberships by conversation id (conversation_members_account_idx is (org_id, account_id, conversation_id) for open rows),
    // each conversation joined by primary key; archived ones are listed too, with a flag, so that a conversation missing from the list always means
    // "no longer a member". Threads are reached through followed threads.
    private const string PageSql = """
        SELECT c.id, c.kind, c.name, c.created_at, c.change_seq, c.last_message_seq, c.archived_at IS NOT NULL AS archived, m.joined_seq
        FROM messaging.conversation_members m
        JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
        WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL AND c.kind <> 'thread' AND m.conversation_id > $3
        ORDER BY m.conversation_id
        LIMIT $4
        """;

    // The plan's boundary of each row ($5, null when nothing is hidden): HistoryBoundarySql.BoundLateral, one probe per row of the page, and only in the
    // statements for a limited organization (the unlimited ones fold the lateral away).
    private static string PlainTail(bool limited) => ") AS q" + HistoryBoundarySql.BoundLateral("q", "0", 5, limited) + " ORDER BY q.id";

    // The same walk, then for the rows of the page only the read state (no row: the position where the membership started) and the unread count,
    // capped at 100, exactly as the conversation list does (ConversationStore.ListWithReadStateSql): the read position is an output column of a
    // limited subquery so that it goes into the index condition under row-level security.
    // The count starts after GREATEST(read position, boundary - 1) (docs/contracts/phase-2.md, flow 12, "Unread counts").
    private static string ReadStateSql(bool limited) => """
        SELECT p.id, p.kind, p.name, p.created_at, p.change_seq, p.last_message_seq, p.archived, p.last_read_seq, p.version, p.seen_seq, unread.n, bnd.vfs
        FROM (
            SELECT page.id, page.kind, page.name, page.created_at, page.change_seq, page.last_message_seq, page.archived,
                COALESCE(r.last_read_seq, page.joined_seq) AS last_read_seq, COALESCE(r.version, 0) AS version, COALESCE(r.seen_seq, 0) AS seen_seq
            FROM (
        """ + PageSql + """

            ) AS page
            LEFT JOIN messaging.read_states r ON r.account_id = $2 AND r.conversation_id = page.id
            ORDER BY page.id
            LIMIT $4) AS p
        """ + HistoryBoundarySql.BoundLateral("p", "p.last_read_seq", 5, limited) + """

        CROSS JOIN LATERAL (
            SELECT count(*)::integer AS n FROM (
                SELECT 1 FROM messaging.messages x
                WHERE x.conversation_id = p.id AND x.seq > bnd.count_from AND x.deleted_at IS NULL AND x.author_account_id <> $2
                ORDER BY x.seq
                LIMIT 100) AS capped
            WHERE p.last_message_seq > bnd.count_from) AS unread
        """;

    private static string PlainSql(bool limited) =>
        "SELECT q.id, q.kind, q.name, q.created_at, q.change_seq, q.last_message_seq, q.archived, bnd.vfs FROM (" + PageSql + PlainTail(limited);

    private static string ReadStateWithParticipantsSql(bool limited) =>
        "SELECT q.*, parts.ids FROM (" + ReadStateSql(limited) + ") AS q" + ConversationStore.ParticipantsLateral + " ORDER BY q.id";

    private static string PlainWithParticipantsSql(bool limited) =>
        "SELECT q.id, q.kind, q.name, q.created_at, q.change_seq, q.last_message_seq, q.archived, bnd.vfs, parts.ids FROM (" + PageSql + ") AS q"
        + HistoryBoundarySql.BoundLateral("q", "0", 5, limited) + ConversationStore.ParticipantsLateral + " ORDER BY q.id";

    /// <summary>The read-state statement for a limited organization (the probe included) and for an unlimited one.</summary>
    internal static readonly string ReadStateOrdered = ReadStateSql(limited: true) + " ORDER BY p.id";

    internal static readonly string ReadStateOrderedUnlimited = ReadStateSql(limited: false) + " ORDER BY p.id";

    // The eight statements of ListConversationsAsync, by (read state, participants, limited).
    private static readonly string[] s_conversationStatements =
    [
        PlainSql(false), PlainSql(true), PlainWithParticipantsSql(false), PlainWithParticipantsSql(true),
        ReadStateOrderedUnlimited, ReadStateOrdered, ReadStateWithParticipantsSql(false), ReadStateWithParticipantsSql(true),
    ];

    // The person's newest mentions by message id (UUIDv7: time order; message_mentions_account_idx), then each message by primary key, its
    // conversation, the parent of a thread, the read position (the state row; a membership's start; 0 for a reader who never joined) and the
    // read rule (a public channel, or an open membership; a thread by its parent), in that bounded set only. Deleted messages have no mention row.
    // A mention below its conversation's plan boundary ($5, null when nothing is hidden) is left out: the open mentions are found first (`open`), then the
    // boundary is probed once per distinct conversation among them (`bounds`; with $5 null a one-time filter skips it, so an unlimited plan pays nothing).
    internal static readonly string OpenMentionsSql = """
        WITH open AS MATERIALIZED (
        SELECT x.conversation_id, x.id, x.seq
        FROM (
            SELECT mm.message_id FROM messaging.message_mentions mm
            WHERE mm.org_id = $1 AND mm.account_id = $2
            ORDER BY mm.message_id DESC
            LIMIT $3) AS recent
        JOIN messaging.messages x ON x.id = recent.message_id AND x.deleted_at IS NULL
        JOIN messaging.conversations c ON c.org_id = x.org_id AND c.id = x.conversation_id
        LEFT JOIN messaging.conversations par ON par.org_id = c.org_id AND par.id = c.parent_conversation_id
        LEFT JOIN messaging.conversation_members own ON own.org_id = c.org_id AND own.conversation_id = c.id AND own.account_id = $2
        LEFT JOIN messaging.read_states r ON r.account_id = $2 AND r.conversation_id = c.id
        WHERE x.seq > COALESCE(r.last_read_seq, own.joined_seq, 0)
          AND (c.kind <> 'thread' OR par.id IS NOT NULL)
          AND (COALESCE(par.kind, c.kind) = 'public_channel'
            OR (par.id IS NULL AND own.account_id IS NOT NULL AND own.left_at IS NULL)
            OR (par.id IS NOT NULL AND EXISTS (
                SELECT 1 FROM messaging.conversation_members pm
                WHERE pm.org_id = $1 AND pm.conversation_id = par.id AND pm.account_id = $2 AND pm.left_at IS NULL)))
        ),
        bounds AS MATERIALIZED (
            SELECT bc.id,
        """ + HistoryBoundarySql.VisibleFromSeq("bc", 5) + """
         AS vfs
            FROM messaging.conversations bc
            WHERE $5::timestamptz IS NOT NULL AND bc.id IN (SELECT DISTINCT o.conversation_id FROM open o)
        )
        SELECT o.conversation_id, o.id, o.seq
        FROM open o
        LEFT JOIN bounds b ON b.id = o.conversation_id
        WHERE o.seq >= COALESCE(b.vfs, 0)
        ORDER BY o.id DESC
        LIMIT $4
        """;

    // feed_pending_created_idx (org_id, created_at): a range probe each.
    internal const string FlagsSql = """
        SELECT EXISTS (SELECT 1 FROM messaging.feed_pending f WHERE f.org_id = $1 AND f.created_at < $2 AND f.created_at > $3),
               EXISTS (SELECT 1 FROM messaging.feed_pending f WHERE f.org_id = $1 AND f.created_at <= $3)
        """;

    public async Task<FeedPosition> GetFeedPositionAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(PositionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new FeedPosition(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "One of the class's fixed statements; every value is a parameter.")]
    public async Task<IReadOnlyList<SyncActivity>> ListActivityAsync(
        Guid organizationId, Guid accountId, long afterSeq, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(visibleFrom is null ? ListActivitySql : ListActivityLimitedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = afterSeq });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        if (visibleFrom is { } from)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = from });
        }

        var rows = new List<SyncActivity>(Math.Min(count, 501));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new SyncActivity(
                reader.GetInt64(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3),
                reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5), visibleFrom is not null && reader.GetBoolean(6)));
        }

        return rows;
    }

    public async Task<IReadOnlySet<Guid>> OpenMembershipsAmongAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(OpenMembershipsAmongSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        var found = new HashSet<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(reader.GetGuid(0));
        }

        return found;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "One of the class's fixed statements; every value is a parameter.")]
    public async Task<IReadOnlyList<SyncConversation>> ListConversationsAsync(
        Guid organizationId, Guid accountId, Guid afterId, int count, bool withReadState, bool withParticipants, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        var sql = s_conversationStatements[(withReadState ? 4 : 0) + (withParticipants ? 2 : 0) + (visibleFrom is null ? 0 : 1)];
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(VisibleFromParameter(visibleFrom));
        var found = new List<SyncConversation>(Math.Min(count, 501));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var kind = reader.GetString(1);
            Guid[]? participants = null;
            if (withParticipants)
            {
                var ordinal = reader.FieldCount - 1;
                if (string.Equals(kind, "dm", StringComparison.Ordinal) || string.Equals(kind, "group_dm", StringComparison.Ordinal))
                {
                    participants = reader.IsDBNull(ordinal) ? [] : reader.GetFieldValue<Guid[]>(ordinal);
                }
            }

            found.Add(new SyncConversation(
                reader.GetGuid(0), kind, reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3),
                reader.GetInt64(4), reader.GetInt64(5), reader.GetBoolean(6),
                withReadState ? new SyncReadState(reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9), reader.GetInt32(10)) : null,
                participants,
                Boundary: visibleFrom is { } at ? new HistoryBoundary(at, reader.GetInt64(withReadState ? 11 : 7), HiddenExist: false) : null));
        }

        return found;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The class's fixed statement; every value is a parameter.")]
    public async Task<IReadOnlyList<OpenMention>> ListOpenMentionsAsync(
        Guid organizationId, Guid accountId, int scanLimit, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(OpenMentionsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = scanLimit });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(VisibleFromParameter(visibleFrom));
        var found = new List<OpenMention>(Math.Min(count, 501));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new OpenMention(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2)));
        }

        return found;
    }

    /// <summary>The visible-from moment as a <c>timestamptz</c> parameter; null when nothing is hidden (the probe then does not run).</summary>
    internal static NpgsqlParameter VisibleFromParameter(DateTimeOffset? visibleFrom) =>
        new() { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz, Value = visibleFrom is { } at ? at : DBNull.Value };

    public async Task<SyncFlags> GetFlagsAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FlagsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = now - SyncService.PendingWindow });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new SyncFlags(reader.GetBoolean(0), reader.GetBoolean(1));
    }
}
