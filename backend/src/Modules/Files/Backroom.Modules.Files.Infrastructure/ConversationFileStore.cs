using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Tabs;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary>The Files tab's candidates (Phase 2 step 25); row-level security limits every statement to the entered organization, and each names it too.</summary>
internal sealed class ConversationFileStore(DatabaseSession session) : IConversationFileStore
{
    // Newest first by (shared_at, id), shared_at being the carrying message's creation time (set when the file is attached). Only attached files, so the partial indexes (status = 'attached') serve every variant: files_conversation_idx without a filter,
    // files_conversation_kind_idx with a kind, files_conversation_uploader_idx with an uploader, files_conversation_uploader_kind_idx with both. The keyset is a row comparison on the index's
    // own order and the floor is the plan's moment itself (the boundary compares the same time), so no hidden file is a candidate; the statement never touches the
    // name or the storage key.
    private const string Head = """
        SELECT f.id, f.uploader_account_id, f.shared_at
        FROM files.files f
        WHERE f.org_id = $1 AND f.conversation_id = $2 AND f.status = 'attached'
          AND (f.shared_at, f.id) < ($3, $4) AND f.shared_at >= $5
        """;

    private const string Tail = """

        ORDER BY f.shared_at DESC, f.id DESC
        LIMIT $6
        """;

    internal const string ListSql = Head + Tail;

    internal const string ListByKindSql = Head + "\n  AND f.kind = $7" + Tail;

    internal const string ListByUploaderSql = Head + "\n  AND f.uploader_account_id = $7" + Tail;

    internal const string ListByKindAndUploaderSql = Head + "\n  AND f.uploader_account_id = $7 AND f.kind = $8" + Tail;

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "One of the class's fixed statements (built from constants); every value is a parameter.")]
    public async Task<IReadOnlyList<FileTabRow>> ListAsync(
        Guid organizationId, Guid conversationId, FileKind? kind, Guid? uploaderAccountId, DateTimeOffset afterCreatedAt, Guid afterId, DateTimeOffset createdFloor, int count, CancellationToken cancellationToken)
    {
        var sql = (kind, uploaderAccountId) switch
        {
            (null, null) => ListSql,
            ({ }, null) => ListByKindSql,
            (null, { }) => ListByUploaderSql,
            _ => ListByKindAndUploaderSql,
        };
        await using var command = new NpgsqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = afterCreatedAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = createdFloor });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        // Positions $7 (and $8): the uploader first, then the kind, as the statements number them.
        if (uploaderAccountId is { } uploader)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = uploader });
        }

        if (kind is { } wantedKind)
        {
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = FileKindNames.Of(wantedKind) });
        }

        var rows = new List<FileTabRow>(Math.Min(count, 101));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new FileTabRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return rows;
    }
}
