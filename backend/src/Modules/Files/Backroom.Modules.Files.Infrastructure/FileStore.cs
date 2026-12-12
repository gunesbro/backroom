using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary>Files; row-level security limits every statement to the entered organization, and each query also names it.</summary>
internal sealed class FileStore(DatabaseSession session) : IFileStore
{
    private const string AddSql = """
        INSERT INTO files.files (id, org_id, uploader_account_id, conversation_id, name, size, declared_type, kind, storage_key, status, created_at, disposition_stored)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, 'pending', $10, true)
        """;

    private const string FindSql = """
        SELECT id, uploader_account_id, conversation_id, name, size, declared_type, detected_type, kind, storage_key, status, created_at, message_id, disposition_stored
        FROM files.files
        WHERE org_id = $1 AND id = $2
        """;

    private const string MarkScanningSql = """
        UPDATE files.files SET status = 'scanning', detected_type = $3, kind = $4
        WHERE org_id = $1 AND id = $2 AND status = 'pending'
        """;

    public async Task AddAsync(NewFile file, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        await using var command = new NpgsqlCommand(AddSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file.Id });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file.OrgId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file.UploaderAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file.ConversationId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = file.Name });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = file.Size });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = file.DeclaredType });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = FileKindNames.Of(file.Kind) });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = file.StorageKey });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = file.CreatedAt });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<FileRecord?> FindAsync(Guid organizationId, Guid fileId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new FileRecord(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetInt64(4),
            reader.GetString(5),
            await reader.IsDBNullAsync(6, cancellationToken) ? null : reader.GetString(6),
            ParseKind(reader.GetString(7)),
            reader.GetString(8),
            ParseStatus(reader.GetString(9)),
            reader.GetFieldValue<DateTimeOffset>(10),
            await reader.IsDBNullAsync(11, cancellationToken) ? null : reader.GetGuid(11),
            reader.GetBoolean(12));
    }

    public async Task<bool> MarkScanningAsync(Guid organizationId, Guid fileId, string detectedType, FileKind kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MarkScanningSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = detectedType });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = FileKindNames.Of(kind) });
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // One conditional statement: only ready files of the uploader, uploaded to the message's conversation (or its thread's parent). A concurrent attach
    // of the same file by another message waits on the row lock and then no longer finds it ready, so a file is attached at most once.
    private const string AttachSql = """
        UPDATE files.files SET status = 'attached', message_id = $4, shared_at = $6
        WHERE org_id = $1 AND id = ANY($5) AND uploader_account_id = $2 AND conversation_id = ANY($3) AND status = 'ready'
        RETURNING id, name, size, kind
        """;

    // Thumbnails (Phase 2 step 25) add their lookup here; until then no file has one.
    private const string DescribeSql = """
        SELECT id, name, size, kind
        FROM files.files
        WHERE org_id = $1 AND id = ANY($2) AND status = 'attached'
        """;

    private const string ReleaseSql = """
        UPDATE files.files SET status = 'deleted', deleted_at = $3
        WHERE org_id = $1 AND message_id = $2 AND status = 'attached'
        """;

    private const string MarkDeletedSql = """
        UPDATE files.files SET status = 'deleted', deleted_at = $3
        WHERE org_id = $1 AND id = $2 AND status IN ('pending', 'scanning', 'ready', 'attached')
        RETURNING message_id
        """;

    public async Task<IReadOnlyList<FileAttachment>> AttachAsync(
        Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, DateTimeOffset sharedAt, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AttachSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = uploaderAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. fileIds] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = sharedAt });
        var attached = new List<FileAttachment>(fileIds.Count);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            attached.Add(new FileAttachment(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), ParseKind(reader.GetString(3)), HasThumbnail: false));
        }

        return attached;
    }

    public async Task<IReadOnlyList<FileAttachment>> DescribeAsync(Guid organizationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(DescribeSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. fileIds] });
        var found = new List<FileAttachment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new FileAttachment(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), ParseKind(reader.GetString(3)), HasThumbnail: false));
        }

        return found;
    }

    public async Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReleaseSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<MarkedDeleted> MarkDeletedAsync(Guid organizationId, Guid fileId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MarkDeletedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new MarkedDeleted(false, null);
        }

        return new MarkedDeleted(true, await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetGuid(0));
    }

    private static FileKind ParseKind(string value) => value switch
    {
        "document" => FileKind.Document,
        "image" => FileKind.Image,
        "spreadsheet" => FileKind.Spreadsheet,
        "archive" => FileKind.Archive,
        "other" => FileKind.Other,
        _ => throw new InvalidOperationException("A stored file has an unknown kind."),
    };

    private static FileStatus ParseStatus(string value) => value switch
    {
        "pending" => FileStatus.Pending,
        "scanning" => FileStatus.Scanning,
        "ready" => FileStatus.Ready,
        "rejected" => FileStatus.Rejected,
        "attached" => FileStatus.Attached,
        "deleted" => FileStatus.Deleted,
        "expired" => FileStatus.Expired,
        _ => throw new InvalidOperationException("A stored file has an unknown status."),
    };
}
