using Npgsql;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>The files messages carry (Phase 2 step 22); row-level security limits every statement to the entered organization.</summary>
internal sealed partial class MessageStore
{
    // One statement for all the rows of a message (at most 10); the position keeps their order.
    private const string AddAttachmentsSql = """
        INSERT INTO messaging.message_attachments (org_id, message_id, file_id, position)
        SELECT $1, $2, attachment.file_id, attachment.position
        FROM unnest($3::uuid[]) WITH ORDINALITY AS attachment(file_id, position)
        """;

    // The primary key (message_id, position) serves the whole page: a bitmap or index scan over the ids.
    private const string ListAttachmentsSql = """
        SELECT message_id, file_id
        FROM messaging.message_attachments
        WHERE message_id = ANY($1)
        ORDER BY message_id, position
        """;

    // The message that carries the file (unique (org_id, file_id)) and its live copies by messages_forward_idx.
    private const string FindFileCarriersSql = """
        SELECT m.id, m.conversation_id, m.seq, c.id, c.conversation_id, c.seq
        FROM messaging.message_attachments a
        JOIN messaging.messages m ON m.id = a.message_id AND m.deleted_at IS NULL
        LEFT JOIN messaging.messages c ON c.org_id = $1 AND c.forward_of_message_id = m.id AND c.deleted_at IS NULL
        WHERE a.org_id = $1 AND a.file_id = $2
        LIMIT $3
        """;

    private const string FindAttachmentMessageSql = "SELECT message_id FROM messaging.message_attachments WHERE org_id = $1 AND file_id = $2";

    private const string RemoveAttachmentSql = "DELETE FROM messaging.message_attachments WHERE org_id = $1 AND file_id = $2 RETURNING message_id";

    public async Task AddAttachmentsAsync(Guid organizationId, Guid messageId, IReadOnlyList<Guid> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        await using var command = new NpgsqlCommand(AddAttachmentsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. fileIds] });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AttachmentRow>> ListAttachmentsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        await using var command = new NpgsqlCommand(ListAttachmentsSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. messageIds] });
        var rows = new List<AttachmentRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new AttachmentRow(reader.GetGuid(0), reader.GetGuid(1)));
        }

        return rows;
    }

    public async Task<IReadOnlyList<FileCarrier>> FindFileCarriersAsync(Guid organizationId, Guid fileId, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindFileCarriersSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        var rows = new List<FileCarrier>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var hasCopy = !await reader.IsDBNullAsync(3, cancellationToken);
            rows.Add(new FileCarrier(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetInt64(2),
                hasCopy ? reader.GetGuid(3) : null,
                hasCopy ? reader.GetGuid(4) : null,
                hasCopy ? reader.GetInt64(5) : null));
        }

        return rows;
    }

    public async Task<Guid?> FindAttachmentMessageAsync(Guid organizationId, Guid fileId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindAttachmentMessageSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    public async Task<Guid?> RemoveAttachmentAsync(Guid organizationId, Guid fileId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(RemoveAttachmentSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }
}
