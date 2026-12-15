using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>The Links and Files tabs' reads (Phase 2 step 25); row-level security limits every statement to the entered organization, and each names it too.</summary>
internal sealed class ConversationTabStore(DatabaseSession session) : IConversationTabStore
{
    // Newest message first, a message's links in their order. message_links_conversation_idx (conversation_id, created_at DESC, message_id DESC, position) serves it.
    // The keyset is one row-wise range condition on the index's own columns (`(created_at, message_id) <= cursor`, which the index scan takes as its start) plus a tail
    // that drops only the cursor message's own links already sent (`position <= cursor`); both parts are needed, since the planner cannot see through an OR and would
    // read every older link of the conversation (or choose a parallel plan). The live message is a LATERAL primary-key probe with LIMIT 1, so the planner never
    // treats the messages table as a join side to scan or hash: it costs one probe per link row looked at. The plan's boundary is the message's number (`m.seq`), the time
    // floor stops the walk where only hidden messages remain, and the filter is in the statement, so LIMIT still returns a full page. A deleted message has no link
    // rows; the check is a second line. The message probe names the organization too (row-level security applies as well).
    internal const string ListLinksSql = """
        SELECT l.message_id, l.position, l.url, l.host, l.created_at, m.author_account_id
        FROM messaging.message_links l
        CROSS JOIN LATERAL (
            SELECT mm.author_account_id, mm.seq, mm.deleted_at
            FROM messaging.messages mm
            WHERE mm.id = l.message_id AND mm.org_id = $1
            LIMIT 1) m
        WHERE l.org_id = $1 AND l.conversation_id = $2
          AND (l.created_at, l.message_id) <= ($3, $4)
          AND NOT (l.created_at = $3 AND l.message_id = $4 AND l.position <= $5)
          AND l.created_at >= $8
          AND m.deleted_at IS NULL AND m.seq >= $7
        ORDER BY l.created_at DESC, l.message_id DESC, l.position
        LIMIT $6
        """;

    // The carriers of the files, resolved once: the attachments by file id (message_attachments_file_key), each carrier message by primary key (a LATERAL probe with
    // LIMIT 1, so a stale statistic of the messages table can never turn it into a scan) and live. Both the bounds and the answer read this one result. The plan's
    // boundary is probed once per distinct carrier conversation that is the asked conversation or a thread of it (a thread reply by its thread's time), into one jsonb
    // object that each row looks up by key (as the saved list does, so many carriers cost no more probes); a conversation missing from it compares as NULL, which hides
    // the row, so a carrier outside the conversation is hidden and never probed.
    internal static readonly string FilterFilesSql = """
        WITH carriers AS MATERIALIZED (
            SELECT a.file_id, m.id AS message_id, m.conversation_id, m.seq
            FROM messaging.message_attachments a
            CROSS JOIN LATERAL (
                SELECT mm.id, mm.conversation_id, mm.seq
                FROM messaging.messages mm
                WHERE mm.id = a.message_id AND mm.org_id = $1 AND mm.deleted_at IS NULL
                LIMIT 1) m
            WHERE a.org_id = $1 AND a.file_id = ANY($2)),
        bounds AS MATERIALIZED (
            SELECT jsonb_object_agg(bc.id::text, bc.root_message_id) AS roots, jsonb_object_agg(bc.id::text,
        """ + HistoryBoundarySql.VisibleFromSeq("bc", 3) + """
        ) AS map
            FROM (SELECT DISTINCT conversation_id FROM carriers) cc
            CROSS JOIN LATERAL (
                SELECT c.id, c.change_seq, c.root_message_id
                FROM messaging.conversations c
                WHERE c.id = cc.conversation_id AND c.org_id = $1 AND (c.id = $4 OR c.parent_conversation_id = $4)
                LIMIT 1) bc)
        SELECT r.file_id, r.message_id, CASE WHEN r.conversation_id <> $4 THEN r.conversation_id END, CASE WHEN r.conversation_id <> $4 THEN (bnd.roots ->> r.conversation_id::text)::uuid END
        FROM carriers r
        CROSS JOIN bounds bnd
        WHERE r.seq >= (bnd.map ->> r.conversation_id::text)::bigint
        """;

    public async Task<IReadOnlyList<LinkRow>> ListLinksAsync(
        Guid organizationId, Guid conversationId, DateTimeOffset afterCreatedAt, Guid afterMessageId, int afterPosition, int count, long visibleFromSeq, DateTimeOffset createdFloor, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ListLinksSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = afterCreatedAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterMessageId });
        command.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)afterPosition });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = visibleFromSeq });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdFloor });
        var rows = new List<LinkRow>(Math.Min(count, 101));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new LinkRow(reader.GetGuid(0), reader.GetInt16(1), reader.GetString(2), reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4), reader.GetGuid(5)));
        }

        return rows;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The class's fixed statement (built once from constants); every value is a parameter.")]
    public async Task<IReadOnlyList<ListableFile>> FilterFilesAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> fileIds, DateTimeOffset? visibleFrom, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FilterFilesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. fileIds] });
        command.Parameters.Add(SyncStore.VisibleFromParameter(visibleFrom));
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        var rows = new List<ListableFile>(fileIds.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ListableFile(reader.GetGuid(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        }

        return rows;
    }
}
