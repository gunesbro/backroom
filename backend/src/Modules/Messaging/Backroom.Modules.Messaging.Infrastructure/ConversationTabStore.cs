using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>The Links and Files tabs' reads (Phase 2 step 25); row-level security limits every statement to the entered organization, and each names it too.</summary>
internal sealed class ConversationTabStore(DatabaseSession session) : IConversationTabStore
{
    // Newest message first, a message's links in their order. message_links_conversation_idx (conversation_id, created_at DESC, message_id DESC, position) serves it:
    // the plain `created_at <=` is the index condition (the walk starts at the cursor's time and the row-wise tail only drops the rows of the cursor's own time that were
    // already sent), the live message is one primary-key probe, and the plan's boundary is its number (`m.seq`), with the time floor stopping the walk where only hidden
    // messages remain. The filter is in the statement, so LIMIT still returns a full page. A deleted message has no link rows; the check is a second line.
    internal const string ListLinksSql = """
        SELECT l.message_id, l.position, l.url, l.host, l.created_at, m.author_account_id
        FROM messaging.message_links l
        JOIN messaging.messages m ON m.id = l.message_id
        WHERE l.org_id = $1 AND l.conversation_id = $2
          AND l.created_at <= $3 AND l.created_at >= $8
          AND ((l.created_at, l.message_id) < ($3, $4) OR ((l.created_at, l.message_id) = ($3, $4) AND l.position > $5))
          AND m.deleted_at IS NULL AND m.seq >= $7
        ORDER BY l.created_at DESC, l.message_id DESC, l.position
        LIMIT $6
        """;

    // The carriers of the files (messages_attachments_file_key serves the lookup), each in a live message of the conversation or of one of its threads, and the plan's
    // boundary of the carrier's own conversation (a thread reply by its thread's time), probed once per distinct carrier conversation of the batch into one jsonb object
    // that each row looks up by key (as the saved list does, so many carriers cost no more probes); a conversation missing from it compares as NULL, which hides the row.
    internal static readonly string FilterFilesSql = """
        WITH bounds AS MATERIALIZED (
            SELECT jsonb_object_agg(bc.id::text,
        """ + HistoryBoundarySql.VisibleFromSeq("bc", 3) + """
        ) AS map
            FROM messaging.conversations bc
            WHERE bc.id IN (
                SELECT cm.conversation_id
                FROM messaging.message_attachments ca
                JOIN messaging.messages cm ON cm.id = ca.message_id
                WHERE ca.org_id = $1 AND ca.file_id = ANY($2)))
        SELECT a.file_id, m.id
        FROM messaging.message_attachments a
        JOIN messaging.messages m ON m.id = a.message_id AND m.deleted_at IS NULL
        JOIN messaging.conversations mc ON mc.id = m.conversation_id
        CROSS JOIN bounds bnd
        WHERE a.org_id = $1 AND a.file_id = ANY($2)
          AND (m.conversation_id = $4 OR mc.parent_conversation_id = $4)
          AND m.seq >= (bnd.map ->> m.conversation_id::text)::bigint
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
            rows.Add(new ListableFile(reader.GetGuid(0), reader.GetGuid(1)));
        }

        return rows;
    }
}
