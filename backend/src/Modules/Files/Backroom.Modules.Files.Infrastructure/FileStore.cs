using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary>Files; row-level security limits every statement to the entered organization, and each query also names it.</summary>
internal sealed class FileStore(DatabaseSession session) : IFileStore
{
    private const string AddSql = """
        INSERT INTO files.files (id, org_id, uploader_account_id, conversation_id, name, size, declared_type, kind, storage_key, status, created_at, disposition_stored, reserved_bytes)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, 'pending', $10, true, $6)
        """;

    private const string FindSql = """
        SELECT id, uploader_account_id, conversation_id, name, size, declared_type, detected_type, kind, storage_key, status, created_at, message_id, disposition_stored
        FROM files.files
        WHERE org_id = $1 AND id = $2
        """;

    // The bytes move from reserved to used in the same statement as the status (flow 12, "File quota"): only the update that finds the file pending
    // moves them, so a retry or a concurrent completion changes the counters once. A pending file has reserved_bytes = size (files_reserved_check).
    private const string MarkScanningSql = """
        WITH moved AS (
            UPDATE files.files SET status = 'scanning', detected_type = $3, kind = $4, reserved_bytes = 0
            WHERE org_id = $1 AND id = $2 AND status = 'pending'
            RETURNING size),
        usage AS (
            UPDATE files.org_usage u SET reserved_bytes = u.reserved_bytes - moved.size, used_bytes = u.used_bytes + moved.size
            FROM moved WHERE u.org_id = $1
            RETURNING 1)
        SELECT (SELECT count(*) FROM moved)::integer, (SELECT count(*) FROM usage)::integer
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
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return CountersMatch(reader.GetInt32(0), reader.GetInt32(1));
    }

    // One conditional statement: only ready files of the uploader, uploaded to the message's conversation (or its thread's parent). A concurrent attach
    // of the same file by another message waits on the row lock and then no longer finds it ready, so a file is attached at most once.
    private const string AttachSql = """
        UPDATE files.files SET status = 'attached', message_id = $4
        WHERE org_id = $1 AND id = ANY($5) AND uploader_account_id = $2 AND conversation_id = ANY($3) AND status = 'ready'
        RETURNING id, name, size, kind
        """;

    // Thumbnails (Phase 2 step 25) add their lookup here; until then no file has one.
    private const string DescribeSql = """
        SELECT id, name, size, kind
        FROM files.files
        WHERE org_id = $1 AND id = ANY($2) AND status = 'attached'
        """;

    // The files of a deleted message leave the used bytes in the same statement (only attached files are counted as used; the update finds each once).
    private const string ReleaseSql = """
        WITH released AS (
            UPDATE files.files SET status = 'deleted', deleted_at = $3, reserved_bytes = 0
            WHERE org_id = $1 AND message_id = $2 AND status = 'attached'
            RETURNING size),
        total AS (SELECT count(*)::integer AS files, COALESCE(sum(size), 0)::bigint AS bytes FROM released),
        usage AS (
            UPDATE files.org_usage u SET used_bytes = u.used_bytes - total.bytes
            FROM total WHERE u.org_id = $1 AND total.files > 0
            RETURNING 1)
        SELECT total.files, (SELECT count(*) FROM usage)::integer FROM total
        """;

    // Frees what the file held: reserved bytes of a pending upload, used bytes of any other counted state, in the delete's own statement. The inner select
    // locks the row first (files before org_usage, the order of every path), and the update finds the file once.
    private const string MarkDeletedSql = """
        WITH marked AS (
            UPDATE files.files f SET status = 'deleted', deleted_at = $3, reserved_bytes = 0
            FROM (SELECT id, status, size FROM files.files WHERE org_id = $1 AND id = $2 AND status IN ('pending', 'scanning', 'ready', 'attached') FOR UPDATE) old
            WHERE f.org_id = $1 AND f.id = old.id
            RETURNING f.message_id, old.status AS was, old.size),
        usage AS (
            UPDATE files.org_usage u
            SET used_bytes = u.used_bytes - CASE WHEN marked.was = 'pending' THEN 0 ELSE marked.size END,
                reserved_bytes = u.reserved_bytes - CASE WHEN marked.was = 'pending' THEN marked.size ELSE 0 END
            FROM marked WHERE u.org_id = $1
            RETURNING 1)
        SELECT marked.message_id, (SELECT count(*) FROM usage)::integer FROM marked
        """;

    public async Task<IReadOnlyList<FileAttachment>> AttachAsync(
        Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(AttachSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = uploaderAccountId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. conversationIds] });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. fileIds] });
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
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var released = reader.GetInt32(0);
        _ = CountersMatch(released, reader.GetInt32(1));
        return released;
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

        var messageId = await reader.IsDBNullAsync(0, cancellationToken) ? (Guid?)null : reader.GetGuid(0);
        _ = CountersMatch(1, reader.GetInt32(1));
        return new MarkedDeleted(true, messageId);
    }

    // A changed file must change the organization's counters in the same statement: no counter row for a file that exists is a bug, so the transaction
    // is rolled back (an exception) instead of letting the numbers drift. Returns whether a file changed.
    private static bool CountersMatch(int changedFiles, int changedUsageRows)
    {
        if (changedUsageRows != (changedFiles > 0 ? 1 : 0))
        {
            throw new InvalidOperationException("The file quota counters of an organization are missing.");
        }

        return changedFiles > 0;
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
