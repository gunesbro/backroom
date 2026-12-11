using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>Messages; row-level security limits every statement to the entered organization.</summary>
internal sealed partial class MessageStore(DatabaseSession session) : IMessageStore
{
    // The quote of a reply comes with the page: one LEFT JOIN by primary key on the original (at most one row per message of the page, no
    // second statement, no N+1). q.id is null when the original row is gone, which reads as a deleted original. left() bounds what is read
    // (code points; the quote is then cut to its length in characters).
    //
    // A thread_broadcast row (Phase 2 step 12) stores no content: its text, blocks, edit time, reactions and pin are its reply's (b), read
    // here by one more LEFT JOIN on the primary key, so the row shows the reply as it is now and still costs no second statement. A root
    // carries its thread summary (thread_id, reply_count, last_reply_at) in its own row.
    private const string Columns = "m.id, m.seq, m.version_seq, m.client_message_id, m.author_account_id, COALESCE(b.text, m.text), m.created_at, m.deleted_at, COALESCE(b.blocks, m.blocks), COALESCE(b.edited_at, m.edited_at), m.reply_to_message_id, q.id, q.deleted_at, q.author_account_id, left(COALESCE(qb.text, q.text, ''), 400), COALESCE(b.reaction_summary, m.reaction_summary), COALESCE(pb.pinned_by, pn.pinned_by), COALESCE(pb.pinned_at, pn.pinned_at), m.kind, m.thread_id, m.reply_count, m.last_reply_at, m.broadcast_of_message_id, b.conversation_id, COALESCE(NOT tf.unfollowed, false), rc.root_message_id, m.forward_of_message_id, m.forward_note_blocks, q.seq";

    // A quote of a thread_broadcast row quotes its reply (qb): the reply's current text; a row is deleted together with its reply.
    private const string QuoteJoin = "LEFT JOIN messaging.messages q ON q.id = m.reply_to_message_id LEFT JOIN messaging.messages qb ON qb.id = q.broadcast_of_message_id LEFT JOIN messaging.messages b ON b.id = m.broadcast_of_message_id";

    // The pin (who and when) comes with the page too: left joins on the primary key of pins, at most one row per message, so no second
    // statement. A thread_broadcast row shows its reply's pin (pb); two plain joins rather than one on an expression, which row-level security
    // would keep out of the index condition.
    private const string PinJoin = "LEFT JOIN messaging.pins pn ON pn.message_id = m.id LEFT JOIN messaging.pins pb ON pb.message_id = m.broadcast_of_message_id";

    // The reader's follow state of a root's thread and the root of a reference row's thread come with the page too (Phase 2 step 12): a LEFT JOIN
    // on the primary key (account_id, thread_id) of thread_followers with the reading account (a parameter; its number follows FollowJoin), and one
    // on conversations by primary key from the reply's conversation. No statement of their own; the follow state is only ever the reader's.
    private const string FollowJoin = "LEFT JOIN messaging.thread_followers tf ON tf.thread_id = m.thread_id AND tf.account_id = ";
    private const string BroadcastRootJoin = "LEFT JOIN messaging.conversations rc ON rc.id = b.conversation_id";

    // A new message's latest change is its creation: version_seq starts as seq. The blocks come back as the database holds them
    // (jsonb keeps no key order or spacing), so the answer to a send is the same as every later read.
    private const string AddSql = """
        INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at, reply_to_message_id, kind)
        VALUES ($1, $2, $3, $4, $4, $5, $6, $7, $8, $9, $10, $11)
        ON CONFLICT (conversation_id, author_account_id, client_message_id) DO NOTHING
        RETURNING blocks
        """;

    private const string FindSql = $"""
        SELECT {Columns}
        FROM messaging.messages m
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$4
        {BroadcastRootJoin}
        WHERE m.conversation_id = $1 AND m.author_account_id = $2 AND m.client_message_id = $3
        """;

    // The anchor of an around read: one row by the primary key, in its conversation.
    private const string FindInConversationSql = $"""
        SELECT {Columns}
        FROM messaging.messages m
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$3
        {BroadcastRootJoin}
        WHERE m.conversation_id = $1 AND m.id = $2 AND m.seq >= $4
        """;

    // History: newest first, by sequence number (commit order), tombstones included (they keep their place). Served by
    // the unique index (conversation_id, seq) read backwards.
    private const string ListBeforeSql = $"""
        SELECT {Columns}
        FROM messaging.messages m
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$4
        {BroadcastRootJoin}
        WHERE m.conversation_id = $1 AND m.seq < $2 AND m.seq >= $5
        ORDER BY m.seq DESC
        LIMIT $3
        """;

    // Forward paging by seq: oldest first.
    private const string ListAfterSql = $"""
        SELECT {Columns}
        FROM messaging.messages m
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$4
        {BroadcastRootJoin}
        WHERE m.conversation_id = $1 AND m.seq > $2 AND m.seq >= $5
        ORDER BY m.seq
        LIMIT $3
        """;

    // Catch-up: everything that changed after the cursor (new and edited messages, tombstones), in the order of the
    // changes. Served by messages_conversation_version_seq_idx.
    private const string ListChangedAfterSql = $"""
        SELECT {Columns}
        FROM messaging.messages m
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$4
        {BroadcastRootJoin}
        WHERE m.conversation_id = $1 AND m.version_seq > $2 AND m.seq >= $5
        ORDER BY m.version_seq
        LIMIT $3
        """;

    // One statement for all the rows of a message (at most 50 accounts).
    private const string AddMentionsSql = """
        INSERT INTO messaging.message_mentions (org_id, message_id, conversation_id, account_id)
        SELECT $1, $2, $3, account_id FROM unnest($4::uuid[]) AS account_id
        """;

    // One statement for all the rows of a message; the position keeps their order in the message.
    private const string AddLinksSql = """
        INSERT INTO messaging.message_links (org_id, conversation_id, message_id, position, url, host, created_at)
        SELECT $1, $2, $3, link.position, link.url, link.host, $6
        FROM unnest($4::text[], $5::text[]) WITH ORDINALITY AS link(url, host, position)
        """;

    // The message, its conversation's parent (a reply in a thread) and its reference row in the parent ("also send to channel"): primary-key
    // probes and one probe of messages_broadcast_of_idx.
    private const string HeadSql = """
        SELECT m.conversation_id, m.author_account_id, m.deleted_at IS NOT NULL, m.kind, m.thread_id, m.broadcast_of_message_id, c.parent_conversation_id, r.id, m.forward_of_message_id, m.seq
        FROM messaging.messages m
        JOIN messaging.conversations c ON c.id = m.conversation_id
        LEFT JOIN messaging.messages r ON r.broadcast_of_message_id = m.id
        WHERE m.id = $1
        """;

    // The reference row: no text and no blocks (the check constraint allows that only for this kind); its number is a new message's.
    private const string AddBroadcastSql = """
        INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, kind, broadcast_of_message_id)
        VALUES ($1, $2, $3, $4, $4, $5, $6, $7, 'thread_broadcast', $8)
        """;

    // Under the parent's row lock (the caller took its next change number): the root's summary and version. A root deleted meanwhile is
    // updated only when its thread existed before this reply (deleting a root keeps its thread); for a new thread no row comes back.
    private const string UpdateThreadSummarySql = """
        UPDATE messaging.messages
        SET thread_id = $2, reply_count = reply_count + 1, last_reply_at = $3, version_seq = $4
        WHERE id = $1 AND kind = 'text' AND (deleted_at IS NULL OR $5)
        RETURNING reply_count
        """;

    // A thread_broadcast row quotes as its reply's current text (it has none of its own); it is deleted when its reply is.
    private const string QuoteSourceSql = """
        SELECT m.conversation_id, m.author_account_id, m.deleted_at IS NOT NULL OR b.deleted_at IS NOT NULL, left(COALESCE(b.text, m.text), 400), m.seq
        FROM messaging.messages m
        LEFT JOIN messaging.messages b ON b.id = m.broadcast_of_message_id
        WHERE m.id = $1
        """;

    // The content and the version change together; a deleted message is never edited (the check constraint would refuse it too).
    // The update runs in a CTE so the answer carries the quote like every read (the quoted original is another row, unchanged here).
    private const string EditSql = $"""
        WITH m AS (
            UPDATE messaging.messages
            SET text = $2, blocks = $3, version_seq = $4, edited_at = $5
            WHERE id = $1 AND deleted_at IS NULL
            RETURNING *)
        SELECT {Columns}
        FROM m
        {QuoteJoin}
        {PinJoin}
        {FollowJoin}$6
        {BroadcastRootJoin}
        """;

    private const string DeleteMentionsSql = "DELETE FROM messaging.message_mentions WHERE message_id = $1 RETURNING account_id";

    private const string DeleteLinksSql = "DELETE FROM messaging.message_links WHERE message_id = $1";

    // One statement: the tombstone and the erasure of everything derived from the content. The data-modifying CTEs run
    // whether or not the update finds a live row; an already deleted message has no rows in them anyway.
    // Taken before the delete statement: a save in flight (it holds the message FOR SHARE) is waited for, and the delete statement's own snapshot, taken after,
    // sees its saved row and erases it. A save that starts later finds the message deleted.
    internal const string LockForDeleteSql = "SELECT 1 FROM messaging.messages WHERE id = $1 FOR UPDATE";

    internal const string DeleteSql = """
        WITH erased_mentions AS (DELETE FROM messaging.message_mentions WHERE message_id = $1),
             erased_links AS (DELETE FROM messaging.message_links WHERE message_id = $1),
             erased_reactions AS (DELETE FROM messaging.reactions WHERE message_id = $1),
             erased_pins AS (DELETE FROM messaging.pins WHERE message_id = $1),
             erased_saved AS (DELETE FROM messaging.saved_items WHERE message_id = $1),
             erased_votes AS (DELETE FROM messaging.poll_votes WHERE message_id = $1),
             erased_options AS (DELETE FROM messaging.poll_options WHERE message_id = $1),
             erased_polls AS (DELETE FROM messaging.polls WHERE message_id = $1),
             erased_attachments AS (DELETE FROM messaging.message_attachments WHERE message_id = $1)
        UPDATE messaging.messages
        SET text = NULL, blocks = NULL, forward_note_blocks = NULL, forward_of_message_id = NULL, edited_at = NULL, reply_to_message_id = NULL, reaction_summary = NULL, version_seq = $2, deleted_at = $3
        WHERE id = $1 AND deleted_at IS NULL
        """;

    // The limits and the insert in one statement, under the conversation row lock the caller holds. "mine" counts the person's reactions on the
    // message (primary key prefix); "msg" reads the message's stored summary, whose length is the number of distinct emoji and which names the
    // emoji it holds. 0 added, 1 already there, 2 person limit, 3 emoji limit.
    private const string AddReactionSql = """
        WITH mine AS (
            SELECT count(*)::int AS total, coalesce(bool_or(emoji = $4), false) AS has
            FROM messaging.reactions
            WHERE message_id = $2 AND account_id = $3),
        msg AS (
            SELECT coalesce(jsonb_array_length(reaction_summary), 0) AS distinct_emoji,
                   coalesce(reaction_summary @> jsonb_build_array(jsonb_build_object('emoji', $4::text)), false) AS known
            FROM messaging.messages
            WHERE id = $2),
        ins AS (
            INSERT INTO messaging.reactions (org_id, message_id, account_id, emoji, created_at)
            SELECT $1, $2, $3, $4, $5
            FROM mine, msg
            WHERE NOT mine.has AND mine.total < 20 AND (msg.known OR msg.distinct_emoji < 50)
            RETURNING 1)
        SELECT CASE WHEN EXISTS (SELECT 1 FROM ins) THEN 0 WHEN mine.has THEN 1 WHEN mine.total >= 20 THEN 2 ELSE 3 END
        FROM mine
        """;

    private const string RemoveReactionSql = "DELETE FROM messaging.reactions WHERE message_id = $1 AND account_id = $2 AND emoji = $3";

    // The summary is changed by one reaction at a time (ReactionSummaryEditor), never rebuilt from the rows, and nothing larger than the
    // one changed entry crosses the wire (a statement of more than about 8 KB stalls on some network paths for tens of milliseconds, and the
    // summary of a popular message is 10 KB): the entry is read alone, and the replacement happens on the server, which also puts the entries in
    // the order of the first reaction time (fixed-width ISO times sort as text), then by code point. Only when a removed person was in an
    // emoji's sample are three more rows read, through reactions_emoji_idx.
    private const string ReadReactionEntrySql = """
        SELECT e::text
        FROM messaging.messages m
        CROSS JOIN LATERAL jsonb_array_elements(coalesce(m.reaction_summary, '[]'::jsonb)) e
        WHERE m.id = $1 AND e->>'emoji' = $2
        """;

    private const string ReplaceReactionEntrySql = """
        UPDATE messaging.messages
        SET version_seq = $2,
            reaction_summary = (
                SELECT jsonb_agg(x.e ORDER BY x.e->'at'->>0, x.e->>'emoji' COLLATE "C")
                FROM (
                    SELECT e FROM jsonb_array_elements(coalesce(reaction_summary, '[]'::jsonb)) e WHERE e->>'emoji' <> $3
                    UNION ALL
                    SELECT $4::jsonb WHERE $4::jsonb IS NOT NULL) x(e))
        WHERE id = $1 AND deleted_at IS NULL
        RETURNING reaction_summary
        """;

    private const string EarliestReactorsSql = """
        SELECT account_id, created_at
        FROM messaging.reactions
        WHERE message_id = $1 AND emoji = $2
        ORDER BY created_at, account_id
        LIMIT 3
        """;

    // reactedByMe for a page: the primary key (message_id, account_id, emoji) serves the array of message ids and the account.
    private const string ListReactedBySql = "SELECT message_id, emoji FROM messaging.reactions WHERE message_id = ANY($1) AND account_id = $2";

    // The limit and the insert in one statement, under the conversation row lock the caller holds: "total" counts the conversation's pins
    // (at most 100 rows of pins_conversation_idx), "existing" finds this message's pin by the primary key. 0 added, 1 already pinned, 2 limit reached.
    private const string AddPinSql = """
        WITH existing AS (SELECT 1 FROM messaging.pins WHERE message_id = $3),
        total AS (SELECT count(*)::int AS n FROM messaging.pins WHERE conversation_id = $2),
        ins AS (
            INSERT INTO messaging.pins (org_id, conversation_id, message_id, pinned_by, pinned_at)
            SELECT $1, $2, $3, $4, $5
            FROM total
            WHERE total.n < 100 AND NOT EXISTS (SELECT 1 FROM existing)
            RETURNING 1)
        SELECT CASE WHEN EXISTS (SELECT 1 FROM ins) THEN 0 WHEN EXISTS (SELECT 1 FROM existing) THEN 1 ELSE 2 END
        """;

    private const string RemovePinSql = "DELETE FROM messaging.pins WHERE message_id = $1";

    private const string SetVersionSql = "UPDATE messaging.messages SET version_seq = $2 WHERE id = $1 AND deleted_at IS NULL";

    // The Pinned tab: newest pin first, keyset on (pinned_at, message_id) served by pins_conversation_idx, the message and its reply quote
    // joined by primary key, so one statement and no N+1; at most $4 rows.
    private const string ListPinsSql = $"""
        SELECT {Columns}
        FROM messaging.pins pn
        JOIN messaging.messages m ON m.id = pn.message_id
        {QuoteJoin}
        LEFT JOIN messaging.pins pb ON pb.message_id = m.broadcast_of_message_id
        {FollowJoin}$5
        {BroadcastRootJoin}
        WHERE pn.conversation_id = $1 AND (pn.pinned_at, pn.message_id) < ($2, $3) AND m.seq >= $6
        ORDER BY pn.pinned_at DESC, pn.message_id DESC
        LIMIT $4
        """;

    // A thread_broadcast row previews its reply's text.
    private const string PreviewSql = """
        SELECT m.id, m.conversation_id, CASE WHEN m.deleted_at IS NULL THEN COALESCE(b.text, m.text) END, m.seq
        FROM messaging.messages m
        LEFT JOIN messaging.messages b ON b.id = m.broadcast_of_message_id
        WHERE m.id = ANY($1)
        """;

    // A forwarded copy (Phase 2 step 16): no content of the original, only the note (text and blocks) and the link to the original. The number
    // is a new message's.
    private const string AddForwardSql = """
        INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, forward_note_blocks, created_at, forward_of_message_id)
        VALUES ($1, $2, $3, $4, $4, $5, $6, $7, $8, $9, $10)
        ON CONFLICT (conversation_id, author_account_id, client_message_id) DO NOTHING
        RETURNING id
        """;

    // The originals of a page of copies, with the reader's access to each, in one statement of primary-key probes (the conversation whose rule applies
    // is the parent of a thread, as in ReadableConversationsSql). A page has at most 100 copies, so at most 100 ids. With the plan's visible-from moment
    // ($3, null when nothing is hidden) the last column tells whether the original is below its own conversation's boundary (one probe per original).
    private static readonly string s_forwardOriginsSql = """
        SELECT o.id, o.conversation_id, o.author_account_id, o.created_at, o.deleted_at IS NOT NULL, o.text, o.blocks,
               COALESCE(pc.kind, oc.kind), COALESCE(pc.name, oc.name), oc.parent_conversation_id, oc.root_message_id,
               (COALESCE(pc.kind, oc.kind) = 'public_channel' OR EXISTS (
                   SELECT 1 FROM messaging.conversation_members cm
                   WHERE cm.org_id = o.org_id AND cm.conversation_id = COALESCE(oc.parent_conversation_id, oc.id) AND cm.account_id = $2 AND cm.left_at IS NULL)),
               o.seq <
        """ + HistoryBoundarySql.VisibleFromSeq("oc", 3) + """

        FROM messaging.messages o
        JOIN messaging.conversations oc ON oc.org_id = o.org_id AND oc.id = o.conversation_id
        LEFT JOIN messaging.conversations pc ON pc.org_id = oc.org_id AND pc.id = oc.parent_conversation_id
        WHERE o.id = ANY($1)
        """;

    // Retried forwards: the derived client message ids on the unique index (conversation_id, author_account_id, client_message_id).
    private const string FindCopiesSql = """
        SELECT m.conversation_id, m.id, m.seq
        FROM unnest($2::uuid[], $3::uuid[]) AS t(conversation_id, client_message_id)
        JOIN messaging.messages m ON m.conversation_id = t.conversation_id AND m.author_account_id = $1 AND m.client_message_id = t.client_message_id
        WHERE m.forward_of_message_id = $4 OR m.deleted_at IS NOT NULL
        """;

    // messages_forward_idx (partial, live copies), stopping at the cap plus one.
    private const string CountLiveCopiesSql = """
        SELECT count(*)::integer FROM (
            SELECT 1 FROM messaging.messages WHERE org_id = $1 AND forward_of_message_id = $2 AND deleted_at IS NULL LIMIT 101) AS copies
        """;

    // Keyset on (conversation_id, id), the order the row locks are taken in; messages_forward_idx serves it.
    private const string ListLiveCopiesSql = """
        SELECT id, conversation_id, text
        FROM messaging.messages
        WHERE org_id = $1 AND forward_of_message_id = $2 AND deleted_at IS NULL AND (conversation_id, id) > ($3, $4)
        ORDER BY conversation_id, id
        LIMIT $5
        """;

    // The class "FWDM" in ASCII; the key is the original's id.
    private const string LockOriginalSql = "SELECT pg_advisory_xact_lock($1, hashtext($2::text))";

    private const int ForwardLockClass = 0x46_57_44_4D;


    public async Task<bool> AddForwardAsync(NewForward copy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(copy);
        await using var command = new NpgsqlCommand(AddForwardSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = copy.Id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = copy.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = copy.ConversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = copy.Seq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = copy.AuthorAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = copy.ClientMessageId });
        command.Parameters.Add(new NpgsqlParameter<string?> { TypedValue = copy.Text });
        command.Parameters.Add(new NpgsqlParameter<string?> { NpgsqlDbType = NpgsqlDbType.Jsonb, TypedValue = copy.NoteBlocks });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = copy.CreatedAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = copy.OriginalMessageId });
        return await command.ExecuteScalarAsync(cancellationToken) is Guid;
    }

    [SuppressMessage("Security", "CA2100", Justification = "The class's fixed statement; every value is a parameter.")]
    public async Task<IReadOnlyList<ForwardOrigin>> ListForwardOriginsAsync(IReadOnlyCollection<Guid> originalIds, Guid readerAccountId, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originalIds);
        await using var command = new NpgsqlCommand(s_forwardOriginsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. originalIds] });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        command.Parameters.Add(SyncStore.VisibleFromParameter(visibleFrom));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<ForwardOrigin>(originalIds.Count);
        while (await reader.ReadAsync(cancellationToken))
        {
            var deleted = reader.GetBoolean(4);
            found.Add(new ForwardOrigin(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetFieldValue<DateTimeOffset>(3),
                deleted,
                !deleted && !reader.IsDBNull(5) ? reader.GetString(5) : null,
                !deleted && !reader.IsDBNull(6) ? reader.GetString(6) : null,
                reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(10) ? null : reader.GetGuid(10),
                reader.GetBoolean(11),
                reader.GetBoolean(12)));
        }

        return found;
    }

    public async Task<IReadOnlyList<ForwardedCopyRef>> FindCopiesAsync(
        Guid authorAccountId, Guid originalId, IReadOnlyList<Guid> conversationIds, IReadOnlyList<Guid> clientMessageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversationIds);
        ArgumentNullException.ThrowIfNull(clientMessageIds);
        await using var command = new NpgsqlCommand(FindCopiesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = authorAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. clientMessageIds] });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = originalId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<ForwardedCopyRef>(conversationIds.Count);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new ForwardedCopyRef(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2)));
        }

        return found;
    }

    public async Task<int> CountLiveCopiesAsync(Guid organizationId, Guid originalId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountLiveCopiesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = originalId });
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    public async Task<IReadOnlyList<ForwardedCopy>> ListLiveCopiesAsync(Guid organizationId, Guid originalId, Guid afterConversationId, Guid afterId, int count, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListLiveCopiesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = originalId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterConversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var copies = new List<ForwardedCopy>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            copies.Add(new ForwardedCopy(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
        }

        return copies;
    }

    public async Task LockOriginalAsync(Guid originalId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockOriginalSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = ForwardLockClass });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = originalId.ToString("D") });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> AddAsync(NewMessage message, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AddSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = message.Id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = message.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = message.ChannelId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = message.Seq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = message.AuthorAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = message.ClientMessageId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = message.Text });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Jsonb, TypedValue = message.Blocks });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = message.CreatedAt });
        command.Parameters.Add(new NpgsqlParameter<Guid?> { TypedValue = message.ReplyToMessageId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = message.Kind });
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task AddMentionsAsync(Guid organizationId, Guid conversationId, Guid messageId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        await using var command = new NpgsqlCommand(AddMentionsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. accountIds] });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddLinksAsync(Guid organizationId, Guid conversationId, Guid messageId, IReadOnlyList<MessageLink> links, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(links);
        var urls = new string[links.Count];
        var hosts = new string[links.Count];
        for (var index = 0; index < links.Count; index++)
        {
            urls[index] = links[index].Url;
            hosts[index] = links[index].Host;
        }

        await using var command = new NpgsqlCommand(AddLinksSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = urls });
        command.Parameters.Add(new NpgsqlParameter<string[]> { TypedValue = hosts });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdAt });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MessageEntry?> FindAsync(Guid channelId, Guid authorAccountId, Guid clientMessageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = channelId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = authorAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = clientMessageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = authorAccountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<MessageEntry?> FindInConversationAsync(Guid conversationId, Guid messageId, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindInConversationSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = visibleFromSeq });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public Task<IReadOnlyList<MessageEntry>> ListBeforeAsync(Guid channelId, long before, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken) =>
        ListAsync(ListBeforeSql, channelId, before, count, readerAccountId, visibleFromSeq, cancellationToken);

    public Task<IReadOnlyList<MessageEntry>> ListAfterAsync(Guid channelId, long after, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken) =>
        ListAsync(ListAfterSql, channelId, after, count, readerAccountId, visibleFromSeq, cancellationToken);

    public Task<IReadOnlyList<MessageEntry>> ListChangedAfterAsync(Guid conversationId, long changedAfter, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken) =>
        ListAsync(ListChangedAfterSql, conversationId, changedAfter, count, readerAccountId, visibleFromSeq, cancellationToken);

    [SuppressMessage("Security", "CA2100", Justification = "Only this class constant SQL statements are passed in; values are parameters.")]
    private async Task<IReadOnlyList<MessageEntry>> ListAsync(string sql, Guid channelId, long cursor, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = channelId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = cursor });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = visibleFromSeq });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var messages = new List<MessageEntry>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(Read(reader));
        }

        return messages;
    }

    public async Task<MessageHead?> FindHeadAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(HeadSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new MessageHead(
                messageId, reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2), reader.GetInt64(9), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8))
            : null;
    }

    public async Task AddBroadcastAsync(NewBroadcast row, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(row);
        await using var command = new NpgsqlCommand(AddBroadcastSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.Id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.ConversationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = row.Seq });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.AuthorAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.ClientMessageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = row.CreatedAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = row.BroadcastOf });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int?> UpdateThreadSummaryAsync(Guid rootMessageId, Guid threadId, DateTimeOffset lastReplyAt, long versionSeq, bool threadExisted, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(UpdateThreadSummarySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = rootMessageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = threadId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = lastReplyAt });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = versionSeq });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = threadExisted });
        return await command.ExecuteScalarAsync(cancellationToken) is int count ? count : null;
    }

    public async Task<QuoteSource?> FindQuoteSourceAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(QuoteSourceSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var deleted = reader.GetBoolean(2);
        return new QuoteSource(reader.GetGuid(0), reader.GetGuid(1), deleted, deleted || reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4));
    }

    public async Task<MessageEntry?> EditAsync(Guid messageId, long versionSeq, string text, string blocks, DateTimeOffset editedAt, Guid readerAccountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(EditSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = text });
        command.Parameters.Add(new NpgsqlParameter<string> { NpgsqlDbType = NpgsqlDbType.Jsonb, TypedValue = blocks });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = versionSeq });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = editedAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<Guid>> DeleteMentionsAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteMentionsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var accounts = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            accounts.Add(reader.GetGuid(0));
        }

        return accounts;
    }

    public async Task DeleteLinksAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DeleteLinksSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(Guid messageId, long versionSeq, DateTimeOffset deletedAt, CancellationToken cancellationToken)
    {
        await using (var lockRow = new NpgsqlCommand(LockForDeleteSql, session.Connection, session.Transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
            await lockRow.ExecuteScalarAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(DeleteSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = versionSeq });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = deletedAt });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<ReactionAdd> AddReactionAsync(Guid organizationId, Guid messageId, Guid accountId, string emoji, DateTimeOffset createdAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AddReactionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = emoji });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdAt });
        return (ReactionAdd)(int)(await command.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("The reaction statement returned no row."));
    }

    public async Task<bool> RemoveReactionAsync(Guid messageId, Guid accountId, string emoji, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RemoveReactionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = emoji });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task<StoredReaction?> ReadReactionEntryAsync(Guid messageId, string emoji, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReadReactionEntrySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = emoji });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ParseEntry(reader.GetString(0)) : null;
    }

    public async Task<IReadOnlyList<ReactionSummary>> ReplaceReactionEntryAsync(Guid messageId, long versionSeq, string emoji, StoredReaction? entry, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReplaceReactionEntrySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = versionSeq });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = emoji });
        command.Parameters.Add(new NpgsqlParameter<string?> { NpgsqlDbType = NpgsqlDbType.Jsonb, TypedValue = entry is null ? null : WriteEntry(entry) });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? ParseSummary(reader.GetString(0)) : [];
    }

    public async Task<IReadOnlyList<Reactor>> ListEarliestReactorsAsync(Guid messageId, string emoji, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(EarliestReactorsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = emoji });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var reactors = new List<Reactor>(ReactionSummary.MaxSample);
        while (await reader.ReadAsync(cancellationToken))
        {
            reactors.Add(new Reactor(reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1)));
        }

        return reactors;
    }

    public async Task<IReadOnlyList<(Guid MessageId, string Emoji)>> ListReactedByAsync(IReadOnlyCollection<Guid> messageIds, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        await using var command = new NpgsqlCommand(ListReactedBySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. messageIds] });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<(Guid, string)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add((reader.GetGuid(0), reader.GetString(1)));
        }

        return found;
    }

    public async Task<PinAdd> AddPinAsync(Guid organizationId, Guid conversationId, Guid messageId, Guid accountId, DateTimeOffset pinnedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AddPinSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = pinnedAt });
        return (PinAdd)(int)(await command.ExecuteScalarAsync(cancellationToken) ?? throw new InvalidOperationException("The pin statement returned no row."));
    }

    public async Task<bool> RemovePinAsync(Guid messageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RemovePinSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task SetVersionAsync(Guid messageId, long versionSeq, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SetVersionSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = versionSeq });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MessageEntry>> ListPinsAsync(Guid conversationId, DateTimeOffset beforeAt, Guid beforeId, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListPinsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = beforeAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = beforeId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = readerAccountId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = visibleFromSeq });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var pins = new List<MessageEntry>(Math.Min(count, 101));
        while (await reader.ReadAsync(cancellationToken))
        {
            pins.Add(Read(reader));
        }

        return pins;
    }

    // Times as fixed-width UTC text with six digits (what PostgreSQL keeps), so they sort as text and parse back to the same instant.
    private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    // One entry of the stored summary: {"emoji", "count", "sample": [account ids], "at": [their times]}; the reads use emoji, count and sample.
    private static string WriteEntry(StoredReaction entry)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("emoji", entry.Emoji);
            writer.WriteNumber("count", entry.Count);
            writer.WriteStartArray("sample");
            foreach (var reactor in entry.Sample)
            {
                writer.WriteStringValue(reactor.AccountId);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("at");
            foreach (var reactor in entry.Sample)
            {
                writer.WriteStringValue(reactor.At.UtcDateTime.ToString(TimeFormat, System.Globalization.CultureInfo.InvariantCulture));
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static StoredReaction ParseEntry(string json)
    {
        using var document = JsonDocument.Parse(json);
        var item = document.RootElement;
        var accounts = item.GetProperty("sample").EnumerateArray().Select(node => node.GetGuid()).ToList();
        var times = item.TryGetProperty("at", out var at)
            ? at.EnumerateArray().Select(node => DateTimeOffset.Parse(node.GetString()!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind)).ToList()
            : [];
        var sample = new List<Reactor>(accounts.Count);
        for (var index = 0; index < accounts.Count; index++)
        {
            sample.Add(new Reactor(accounts[index], index < times.Count ? times[index] : DateTimeOffset.MinValue));
        }

        return new StoredReaction(item.GetProperty("emoji").GetString()!, item.GetProperty("count").GetInt32(), sample);
    }

    // The stored summary: [{"emoji", "count", "sample": [account ids]}]; reactedByMe is the reader's and is filled by the service.
    private static List<ReactionSummary> ParseSummary(string json)
    {
        using var document = JsonDocument.Parse(json);
        var summary = new List<ReactionSummary>(document.RootElement.GetArrayLength());
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var sample = new List<Guid>(ReactionSummary.MaxSample);
            foreach (var account in item.GetProperty("sample").EnumerateArray())
            {
                sample.Add(account.GetGuid());
            }

            summary.Add(new ReactionSummary(item.GetProperty("emoji").GetString()!, item.GetProperty("count").GetInt32(), ReactedByMe: false, sample));
        }

        return summary;
    }

    public async Task<IReadOnlyList<MessagePreviewSource>> ListForPreviewAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        await using var command = new NpgsqlCommand(PreviewSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. messageIds] });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<MessagePreviewSource>(messageIds.Count);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new MessagePreviewSource(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3)));
        }

        return found;
    }

    // A reply (reply_to_message_id set) quotes its original: a live one with author and text, a deleted one or one whose row is gone with its id only.
    private static MessageQuote? ReadQuote(NpgsqlDataReader reader)
    {
        if (reader.IsDBNull(10))
        {
            return null;
        }

        var originalId = reader.GetGuid(10);
        var quote = reader.IsDBNull(11) || !reader.IsDBNull(12) || reader.IsDBNull(14)
            ? MessageQuote.OfDeleted(originalId)
            : MessageQuote.Of(originalId, reader.GetGuid(13), reader.GetString(14));
        return reader.IsDBNull(28) ? quote : quote with { Seq = reader.GetInt64(28) };
    }

    // A tombstone never carries content, whatever the row holds (the check constraint keeps it empty as well).
    private static MessageEntry Read(NpgsqlDataReader reader)
    {
        DateTimeOffset? deletedAt = reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7);

        // A forwarded copy stores no content of its original (Phase 2 step 16): its text is the note's (empty without one), its blocks are empty, and
        // the original's content comes with the page (ForwardView), per reader.
        Guid? forwardOf = reader.IsDBNull(26) ? null : reader.GetGuid(26);
        var isCopy = deletedAt is null && forwardOf is not null;
        return new MessageEntry(
            reader.GetGuid(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetGuid(3),
            reader.GetGuid(4),
            deletedAt is null && !reader.IsDBNull(5) ? reader.GetString(5) : isCopy ? string.Empty : null,
            deletedAt is null && !reader.IsDBNull(8) ? reader.GetString(8) : isCopy ? "[]" : null,
            reader.GetFieldValue<DateTimeOffset>(6),
            deletedAt,
            deletedAt is null && !reader.IsDBNull(9) ? reader.GetFieldValue<DateTimeOffset>(9) : null,
            deletedAt is null ? ReadQuote(reader) : null,
            deletedAt is null ? (reader.IsDBNull(15) ? [] : ParseSummary(reader.GetString(15))) : null,
            deletedAt is not null || reader.IsDBNull(16) ? PinState.NotPinned : new PinState(new MessagePin(reader.GetGuid(16), reader.GetFieldValue<DateTimeOffset>(17))),
            reader.GetString(18),
            reader.IsDBNull(19) ? null : new ThreadSummary(reader.GetGuid(19), reader.GetInt32(20), reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21), reader.GetBoolean(24)),
            // A reference row whose thread row is missing (impossible under the foreign key) loses broadcastOf.
            deletedAt is null && !reader.IsDBNull(22) && !reader.IsDBNull(23) && !reader.IsDBNull(25) ? new BroadcastReference(reader.GetGuid(22), reader.GetGuid(23), reader.GetGuid(25)) : null,
            isCopy ? forwardOf : null,
            isCopy && !reader.IsDBNull(27) ? reader.GetString(27) : null);
    }
}
