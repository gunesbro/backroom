using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary>Files; row-level security limits every statement to the entered organization, and each query also names it.</summary>
internal sealed class FileStore(DatabaseSession session, Microsoft.Extensions.Logging.ILogger<FileStore> logger) : IFileStore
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

    // Only the update that finds the file pending moves it on and returns its size, so a retry or a concurrent completion changes the counters once. The
    // bytes then move from reserved to used (QuotaCounters, flow 12, "File quota"). A pending file has reserved_bytes = size (files_reserved_check).
    private const string MarkScanningSql = """
        UPDATE files.files SET status = 'scanning', detected_type = $3, kind = $4, reserved_bytes = 0
        WHERE org_id = $1 AND id = $2 AND status = 'pending'
        RETURNING size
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
        long size;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return false;
            }

            size = reader.GetInt64(0);
        }

        await QuotaCounters.ApplyAsync(session.Connection, session.Transaction, [new QuotaDelta(organizationId, size, -size)], "complete", logger, cancellationToken);
        return true;
    }

    // A file shows a thumbnail once the worker made them (both widths are written in one transaction); a probe of the primary key of files.thumbnails.
    private const string HasThumbnailSql = "EXISTS (SELECT 1 FROM files.thumbnails t WHERE t.org_id = f.org_id AND t.file_id = f.id AND t.width_key = 64)";

    // One conditional statement: only ready files of the uploader, uploaded to the message's conversation (or its thread's parent). A concurrent attach
    // of the same file by another message waits on the row lock and then no longer finds it ready, so a file is attached at most once.
    private const string AttachSql = """
        UPDATE files.files f SET status = 'attached', message_id = $4, shared_at = $6
        WHERE f.org_id = $1 AND f.id = ANY($5) AND f.uploader_account_id = $2 AND f.conversation_id = ANY($3) AND f.status = 'ready'
        RETURNING f.id, f.name, f.size, f.kind
        """;

    // A separate statement after the update: inside the update a probe would see the snapshot from before a wait on the row lock (a thumbnail the worker committed meanwhile).
    internal const string HasThumbnailsSql = "SELECT file_id FROM files.thumbnails WHERE org_id = $1 AND file_id = ANY($2) AND width_key = 64";

    // The second delete of a file (final_purge_at; $3 is the time it leaves): a file that may still receive an upload (it leaves within 24 hours of its creation) or a thumbnail object
    // (an image without thumbnail rows: the worker may be writing them as it leaves; its background work ends well within the hour, ThumbnailJob.WorkTimeout) is purged a second time later.
    private const string LatePurgeSql = """
        CASE WHEN f.kind = 'image' AND f.ready_at IS NOT NULL AND NOT EXISTS (SELECT 1 FROM files.thumbnails t WHERE t.org_id = f.org_id AND t.file_id = f.id)
             THEN greatest($3 + interval '1 hour', CASE WHEN $3 < f.created_at + interval '24 hours' THEN f.created_at + interval '24 hours' END)
             WHEN $3 < f.created_at + interval '24 hours' THEN f.created_at + interval '24 hours' END
        """;

    private const string DescribeSql = $"""
        SELECT f.id, f.name, f.size, f.kind, {HasThumbnailSql}
        FROM files.files f
        WHERE f.org_id = $1 AND f.id = ANY($2) AND f.status = 'attached'
        """;

    private const string FindThumbnailSql = "SELECT storage_key FROM files.thumbnails WHERE org_id = $1 AND file_id = $2 AND width_key = $3";

    // The files of a deleted message (only attached files are counted as used; the update finds each once): their sizes leave the used bytes afterwards.
    private const string ReleaseSql = $"""
        UPDATE files.files f SET status = 'deleted', deleted_at = $3, reserved_bytes = 0,
            final_purge_at = {LatePurgeSql}
        WHERE f.org_id = $1 AND f.message_id = $2 AND f.status = 'attached'
        RETURNING f.size
        """;

    // The inner select locks the row, the update finds the file once; what it held (reserved bytes of a pending upload, used bytes of any other counted
    // state) is freed afterwards.
    private const string MarkDeletedSql = $"""
        UPDATE files.files f SET status = 'deleted', deleted_at = $3, reserved_bytes = 0,
            final_purge_at = {LatePurgeSql}
        FROM (SELECT id, status, size FROM files.files WHERE org_id = $1 AND id = $2 AND status IN ('pending', 'scanning', 'ready', 'attached') FOR UPDATE) old
        WHERE f.org_id = $1 AND f.id = old.id
        RETURNING f.message_id, old.status, old.size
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
            attached.Add(new FileAttachment(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), ParseKind(reader.GetString(3)), false));
        }

        await reader.DisposeAsync();
        if (attached.Count == 0)
        {
            return attached;
        }

        await using var probe = new NpgsqlCommand(HasThumbnailsSql, session.Connection, session.Transaction);
        probe.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        probe.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. attached.Select(file => file.FileId)] });
        var withThumbnails = new HashSet<Guid>();
        await using (var probeReader = await probe.ExecuteReaderAsync(cancellationToken))
        {
            while (await probeReader.ReadAsync(cancellationToken))
            {
                withThumbnails.Add(probeReader.GetGuid(0));
            }
        }

        return [.. attached.Select(file => withThumbnails.Contains(file.FileId) ? file with { HasThumbnail = true } : file)];
    }

    public async Task<string?> FindThumbnailKeyAsync(Guid organizationId, Guid fileId, int width, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(FindThumbnailSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = width });
        return await command.ExecuteScalarAsync(cancellationToken) as string;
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
            found.Add(new FileAttachment(reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), ParseKind(reader.GetString(3)), reader.GetBoolean(4)));
        }

        return found;
    }

    public async Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ReleaseSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        long bytes = 0;
        var released = 0;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                released++;
                bytes += reader.GetInt64(0);
            }
        }

        await QuotaCounters.ApplyAsync(session.Connection, session.Transaction, [new QuotaDelta(organizationId, -bytes, 0)], "message-delete", logger, cancellationToken);
        return released;
    }

    public async Task<MarkedDeleted> MarkDeletedAsync(Guid organizationId, Guid fileId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(MarkDeletedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        Guid? messageId;
        string was;
        long size;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new MarkedDeleted(false, null);
            }

            messageId = await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetGuid(0);
            was = reader.GetString(1);
            size = reader.GetInt64(2);
        }

        // A pending upload held a reservation, every other state held used bytes.
        var delta = string.Equals(was, "pending", StringComparison.Ordinal) ? new QuotaDelta(organizationId, 0, -size) : new QuotaDelta(organizationId, -size, 0);
        await QuotaCounters.ApplyAsync(session.Connection, session.Transaction, [delta], "delete", logger, cancellationToken);
        return new MarkedDeleted(true, messageId);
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
