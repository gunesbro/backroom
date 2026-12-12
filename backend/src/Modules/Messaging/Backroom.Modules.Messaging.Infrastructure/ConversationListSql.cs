using System.Collections.Concurrent;
using System.Text;
using Backroom.Modules.Messaging.Application.Conversations;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>What changes the list statement: everything else is a parameter. A finite set (the filters are fixed strings), so the statements are cached.</summary>
internal readonly record struct ListShape(
    bool Archived, bool ReadState, bool Participants, bool Prefs, string? Filter, bool HasKind, bool DirectKind, bool HasParticipantFilter, bool Limited = false);

/// <summary>A list statement and the numbers of its optional parameters (0 = the statement has none); $1 to $6 are always the account's organization, the account, the keyset, the count and the plan's visible-from moment (null when nothing is hidden).</summary>
internal sealed record BuiltList(string Sql, int NowParameter, int KindParameter, int ParticipantsParameter);

/// <summary>
/// The conversation list statement (docs/contracts/phase-2.md, "Server details (step 17)"; docs/adr/0011): one keyset page of the person's open memberships
/// joined to their conversations by primary key, newest message first. Built from fixed text only; every value is a parameter.
/// <list type="bullet">
/// <item>The prefs (<c>conversation_prefs</c>, a primary-key probe per membership) join the page's own query, so the filters and the default list's "hidden"
/// rule run before the <c>LIMIT</c>; no row per conversation is read afterwards.</item>
/// <item>The read state and unread count follow the page (one probe and one capped index-only count per row of the page, the plan of step 11). The
/// <c>unread</c> filter needs the exact count before the limit: its candidates (those whose newest message is past the read position, at most 10,000, the
/// membership limit) are counted lazily in list order and the walk stops at the page size.</item>
/// <item>The read position is an output column of a subquery that cannot be flattened (a limited one) so that row-level security lets it into the index
/// condition of the count.</item>
/// </list>
/// Output columns: id, kind, name, created_at, sort_at; then (read state) last_read_seq, version, unread; then (prefs) section_id, starred, muted,
/// muted_until, muted_forever, hidden, last_message_at, then the newest live message's id, author and text (preview_id, preview_author, preview_text), then no_visible_messages; then (participants) the other members.
/// </summary>
internal static class ConversationListSql
{
    /// <summary>The membership limit (docs/contracts/phase-2.md): the candidates of the <c>unread</c> filter never exceed it.</summary>
    private const int MaxMemberships = 10_000;

    private static readonly ConcurrentDictionary<ListShape, BuiltList> s_cache = new();

    public static BuiltList For(ListShape shape) => s_cache.GetOrAdd(shape, Build);

    public static ListShape ShapeOf(ConversationListQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return new ListShape(
            query.Archived, query.WithReadState, query.WithParticipants, query.WithPrefs, query.WithPrefs ? query.Filter : null,
            query.WithPrefs && query.Kind is not null and not ConversationFilters.DirectKind, query.WithPrefs && query.Kind is ConversationFilters.DirectKind,
            query.WithPrefs && query.ParticipantIds is not null, query.VisibleFrom is not null);
    }

    private static BuiltList Build(ListShape shape)
    {
        var next = 7;
        var now = shape.Prefs ? next++ : 0;
        var kind = shape.HasKind ? next++ : 0;
        var participants = shape.HasParticipantFilter ? next++ : 0;
        var unreadFilter = string.Equals(shape.Filter, ConversationFilters.Unread, StringComparison.Ordinal);

        // The page's own query: memberships, conversations, prefs; the read state too for the unread filter.
        var inner = new StringBuilder("SELECT c.id, c.kind, c.name, c.created_at, " + SortAt + " AS sort_at, c.last_message_seq, m.joined_seq");
        if (shape.Prefs)
        {
            inner.Append(CultureInfoless(", pr.section_id, COALESCE(pr.starred, false) AS starred, COALESCE(pr.muted_until > $", now, ", false) AS muted, "
                + "CASE WHEN isfinite(pr.muted_until) AND pr.muted_until > $", now, " THEN pr.muted_until END AS muted_until, "
                + "COALESCE(pr.muted_until = 'infinity'::timestamptz, false) AS muted_forever, "
                + "COALESCE(pr.hidden_until_seq IS NOT NULL AND c.last_message_seq <= pr.hidden_until_seq, false) AS hidden, c.last_message_at"));
        }

        if (unreadFilter)
        {
            inner.Append(", COALESCE(r.last_read_seq, m.joined_seq) AS last_read_seq, COALESCE(r.version, 0) AS version");
        }

        inner.Append("""

             FROM messaging.conversation_members m
             JOIN messaging.conversations c ON c.org_id = m.org_id AND c.id = m.conversation_id
            """);
        if (shape.Prefs)
        {
            inner.Append("\n LEFT JOIN messaging.conversation_prefs pr ON pr.org_id = m.org_id AND pr.account_id = m.account_id AND pr.conversation_id = c.id");
        }

        if (unreadFilter)
        {
            inner.Append("\n LEFT JOIN messaging.read_states r ON r.account_id = $2 AND r.conversation_id = c.id");
        }

        inner.Append("\n WHERE m.org_id = $1 AND m.account_id = $2 AND m.left_at IS NULL AND c.kind <> 'thread' AND ");
        inner.Append(shape.Archived ? "c.archived_at IS NOT NULL" : "c.archived_at IS NULL");
        inner.Append(" AND (" + SortAt + ", c.id) < ($3, $4)");
        if (shape.HasKind)
        {
            inner.Append(CultureInfoless(" AND c.kind = $", kind, string.Empty));
        }
        else if (shape.DirectKind)
        {
            inner.Append(" AND c.kind IN ('dm', 'group_dm')");
        }

        if (shape.Prefs)
        {
            inner.Append(shape.Filter switch
            {
                null when !shape.Archived => " AND (pr.hidden_until_seq IS NULL OR c.last_message_seq > pr.hidden_until_seq)",
                ConversationFilters.Starred => " AND pr.starred",
                ConversationFilters.Muted => CultureInfoless(" AND pr.muted_until > $", now, string.Empty),
                ConversationFilters.Groups => " AND c.kind = 'group_dm'",
                ConversationFilters.People => " AND c.kind = 'dm'",
                // Under a plan limit a conversation whose newest message is older than the visible-from moment has nothing visible to count, so it is no
                // candidate (no probe for it).
                ConversationFilters.Unread when shape.Limited => " AND c.last_message_seq > COALESCE(r.last_read_seq, m.joined_seq) AND c.last_message_at >= $6",
                ConversationFilters.Unread => " AND c.last_message_seq > COALESCE(r.last_read_seq, m.joined_seq)",
                _ => string.Empty,
            });
        }

        if (shape.HasParticipantFilter)
        {
            inner.Append(CultureInfoless(
                " AND c.kind IN ('dm', 'group_dm') AND EXISTS (SELECT 1 FROM messaging.conversation_members pm WHERE pm.org_id = $1 AND pm.conversation_id = c.id AND pm.account_id = ANY($",
                participants,
                ") AND pm.account_id <> $2 AND pm.left_at IS NULL)"));
        }

        inner.Append("\n ORDER BY sort_at DESC, c.id DESC");

        // With prefs, the page rows also carry last_message_seq and the boundary (vfs) for the preview layer, which decides lastMessageAt by seq.
        var extra = shape.Prefs ? (shape.ReadState ? ", p.last_message_seq, bnd.vfs" : ", p.last_message_seq") : string.Empty;

        const string PrefsColumns = ", {0}.section_id, {0}.starred, {0}.muted, {0}.muted_until, {0}.muted_forever, {0}.hidden, {0}.last_message_at";
        var prefsOf = (string alias) => shape.Prefs ? string.Format(System.Globalization.CultureInfo.InvariantCulture, PrefsColumns, alias) : string.Empty;

        string core;
        if (!shape.ReadState)
        {
            core = $"SELECT p.id, p.kind, p.name, p.created_at, p.sort_at{prefsOf("p")}{extra} FROM ({inner}\n LIMIT $5) AS p ORDER BY p.sort_at DESC, p.id DESC";
        }
        else if (unreadFilter)
        {
            core = $"""
                SELECT p.id, p.kind, p.name, p.created_at, p.sort_at, p.last_read_seq, p.version, unread.n{prefsOf("p")}{extra}
                FROM ({inner}
                 LIMIT {MaxMemberships}) AS p{HistoryBoundarySql.BoundLateral("p", "p.last_read_seq", 6, shape.Limited)}
                CROSS JOIN LATERAL ({UnreadCount}) AS unread
                WHERE unread.n > 0
                ORDER BY p.sort_at DESC, p.id DESC
                LIMIT $5
                """;
        }
        else
        {
            core = $"""
                SELECT p.id, p.kind, p.name, p.created_at, p.sort_at, p.last_read_seq, p.version, unread.n{prefsOf("p")}{extra}
                FROM (
                    SELECT page.id, page.kind, page.name, page.created_at, page.sort_at, page.last_message_seq{prefsOf("page")},
                        COALESCE(r.last_read_seq, page.joined_seq) AS last_read_seq, COALESCE(r.version, 0) AS version
                    FROM ({inner}
                     LIMIT $5) AS page
                    LEFT JOIN messaging.read_states r ON r.account_id = $2 AND r.conversation_id = page.id
                    ORDER BY page.sort_at DESC, page.id DESC
                    LIMIT $5) AS p{HistoryBoundarySql.BoundLateral("p", "p.last_read_seq", 6, shape.Limited, shape.Prefs ? null : "p.last_message_seq > p.last_read_seq")}
                CROSS JOIN LATERAL ({UnreadCount}) AS unread
                ORDER BY p.sort_at DESC, p.id DESC
                """;
        }

        // The newest live message of each row of the page (docs/contracts/phase-2.md, "Server details (step 17)"): one bounded probe (the newest 50 live messages, by
        // messages_unread_idx) per page row, inside the same statement.
        if (shape.Prefs)
        {
            var vfs = shape.ReadState ? "w.vfs" : "bnd.vfs";
            var own = shape.ReadState ? string.Empty : HistoryBoundarySql.BoundLateral("w", "0", 6, shape.Limited);
            var readColumns = shape.ReadState ? ", w.last_read_seq, w.version, w.n" : string.Empty;
            core = $"SELECT w.id, w.kind, w.name, w.created_at, w.sort_at{readColumns}, w.section_id, w.starred, w.muted, w.muted_until, w.muted_forever, w.hidden, "
                + $"CASE WHEN w.last_message_seq < {vfs} THEN NULL ELSE w.last_message_at END AS last_message_at, "
                + $"pv.id AS preview_id, pv.author_account_id AS preview_author, pv.text AS preview_text, (w.last_message_seq > 0 AND w.last_message_seq < {vfs}) AS no_visible_messages FROM ({core}) AS w{own}{PreviewLateral(vfs)} ORDER BY w.sort_at DESC, w.id DESC";
        }

        var sql = shape.Participants
            ? "SELECT q.*, parts.ids FROM (" + core + ") AS q" + ConversationStore.ParticipantsLateral + " ORDER BY q.sort_at DESC, q.id DESC"
            : core;
        return new BuiltList(sql, now, kind, participants);
    }

    // A thread_broadcast row previews its reply's text (as IMessagePreviews does); a message without text (a forward without a note) is skipped. The text is cut
    // to 125 characters here (more than the 120 shown, so that the cut back to a text element boundary happens in the application) to keep the page small.
    // The look-back is bounded: the newest 50 live messages are read first (a backward scan of the partial index messages_unread_idx, which holds live rows only),
    // then the first of them with text is taken, so rows without text (forwards without a note, polls) cannot make the probe walk a long history.
    private static string PreviewLateral(string vfs) => """

         LEFT JOIN LATERAL (
            SELECT x.id, COALESCE(b.author_account_id, x.author_account_id) AS author_account_id, left(COALESCE(b.text, x.text), 125) AS text
            FROM (
                SELECT m.id, m.seq, m.author_account_id, m.text, m.broadcast_of_message_id
                FROM messaging.messages m
                WHERE m.conversation_id = w.id AND m.deleted_at IS NULL AND m.seq >=
        """ + " " + vfs + """

                ORDER BY m.seq DESC
                LIMIT 50) AS x
            LEFT JOIN messaging.messages b ON b.id = x.broadcast_of_message_id
            WHERE COALESCE(b.text, x.text) IS NOT NULL
            ORDER BY x.seq DESC
            LIMIT 1) AS pv ON true
        """;

    // The unread count, capped at 100 (docs/adr/0011): runs only when the newest message is after the read position, on messages_unread_idx. It starts after
    // bnd.count_from, GREATEST(read position, plan boundary - 1) (docs/contracts/phase-2.md, flow 12, "Unread counts").
    private const string UnreadCount = """
        SELECT count(*)::integer AS n FROM (
            SELECT 1 FROM messaging.messages x
            WHERE x.conversation_id = p.id AND x.seq > bnd.count_from AND x.deleted_at IS NULL AND x.author_account_id <> $2
            ORDER BY x.seq
            LIMIT 100) AS capped
        WHERE p.last_message_seq > bnd.count_from
        """;

    // The sort key comes from the newest visible message (docs/contracts/phase-2.md, flow 12): when the newest message is older than the visible-from moment ($6)
    // every message is hidden, so the row sorts by its creation. It is decided by time because it filters and orders every membership before the page (a probe per
    // membership would not be bounded); the page rows decide lastMessageAt and the preview by seq. As time passes a key can only move down (created_at is never after
    // last_message_at), so a keyset walk never skips a conversation; at worst one shown on an earlier page shows again on a later one (clients merge by id, as they
    // do when a new message moves a conversation up). With $6 null the key is as before.
    private const string SortAt = "CASE WHEN c.last_message_at < $6 THEN c.created_at ELSE COALESCE(c.last_message_at, c.created_at) END";

    // Text with parameter numbers written in: "head" + $number + "tail" (+ number + tail ...), never a value from a request.
    private static string CultureInfoless(string head, int number, string tail) =>
        string.Concat(head, number.ToString(System.Globalization.CultureInfo.InvariantCulture), tail);

    private static string CultureInfoless(string text1, int number1, string text2, int number2, string text3)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        return string.Concat(text1, number1.ToString(invariant), text2, number2.ToString(invariant), text3);
    }
}
