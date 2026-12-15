using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Files.Application.Access;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>
/// Uploads, completion and signed downloads (docs/contracts/phase-2.md, flow 6, steps 1, 2, 3 and 5). The endpoint has
/// checked the membership (and <c>files.upload</c> for a start). The client uploads straight to storage; the cell only
/// signs, checks and records. Names are never logged; logs carry ids only.
/// </summary>
internal sealed partial class FileService(
    IFileStore files,
    IFileStorageProvider storageProvider,
    FileAccessCheck access,
    UploadBrakes brakes,
    IFileQuotaStore quotas,
    FileQuotaPolicy quotaPolicy,
    IIdGenerator ids,
    IOutbox outbox,
    IOrganizationContext context,
    TimeProvider timeProvider,
    ILogger<FileService> logger)
{
    /// <summary>100 MB per file for everyone (requirements, "Dosyalar, arama ve komut paleti").</summary>
    public const long MaxSize = 100L * 1024 * 1024;

    /// <summary>How long an upload URL stays valid (flow 6, step 1).</summary>
    public static readonly TimeSpan UploadUrlLifetime = TimeSpan.FromMinutes(15);

    /// <summary>How long a download URL stays valid (flow 6, step 5; "Privacy rules": 60 seconds).</summary>
    public static readonly TimeSpan DownloadUrlLifetime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The most a completion spends on storage calls (size, first bytes, delete), retries included: it holds the unit of
    /// work's pooled connection meanwhile, so a slow store fails the request instead of starving the pool.
    /// </summary>
    public static readonly TimeSpan CompletionStorageBudget = TimeSpan.FromSeconds(15);

    public static readonly Error UploadInvalid =
        Error.Validation("files.upload_invalid", "An upload needs a conversation and a size of at least 1 byte.");

    public static readonly Error TooLarge =
        Error.ContentTooLarge("files.too_large", "A file can be at most 100 MB.");

    public static readonly Error NameInvalid =
        Error.Validation("files.name_invalid", "The file name must be 1 to 255 characters without path separators or control characters.");

    public static readonly Error TypeNotAllowed =
        Error.Validation("files.type_not_allowed", "This content type is not allowed; use application/octet-stream for other files.");

    public static readonly Error ConversationNotFound =
        Error.NotFound("files.conversation_not_found", "The conversation was not found.");

    /// <summary>Unknown, refused and not yet usable files get the same answer, so it reveals nothing (flow 6, step 5).</summary>
    public static readonly Error NotFound =
        Error.NotFound("files.not_found", "The file was not found.");

    public static readonly Error QuotaExceeded =
        Error.Conflict("files.quota_exceeded", "The organization's file quota is used up.");

    public static readonly Error UploadIncomplete =
        Error.Conflict("files.upload_incomplete", "The uploaded object is missing or its size differs from the declared size.");

    public static readonly Error ScanPending =
        Error.Conflict("files.scan_pending", "The file is being scanned and cannot be used yet.");

    public static readonly Error TypeMismatch =
        Error.Conflict("files.type_mismatch", "The uploaded content does not match the declared content type.");

    public async Task<StartOutcome> StartAsync(
        Guid accountId, Guid? conversationId, string? name, long? size, string? contentType, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        if (conversationId is not { } conversation || conversation == Guid.Empty || size is not { } declaredSize || declaredSize < 1)
        {
            return StartOutcome.Failed(UploadInvalid);
        }

        if (declaredSize > MaxSize)
        {
            return StartOutcome.Failed(TooLarge);
        }

        if (!FileName.TryNormalize(name, out var normalizedName))
        {
            return StartOutcome.Failed(NameInvalid);
        }

        if (!FileTypes.TryGet(contentType, out var type))
        {
            return StartOutcome.Failed(TypeNotAllowed);
        }

        if (!await access.CanPostAsync(organizationId, conversation, accountId, cancellationToken))
        {
            return StartOutcome.Failed(ConversationNotFound);
        }

        var now = StoredTime.Now(timeProvider);
        if (await brakes.CountStartAsync(organizationId, accountId, declaredSize, now, cancellationToken) is { } limited)
        {
            LogRateLimited(logger, organizationId, accountId);
            return StartOutcome.Failed(limited);
        }

        // The quota's reservation (flow 12, "File quota"): in this transaction, after the brakes and before the row is written, so a refusal rolls back the
        // brakes' counting too and an upload that fails later releases its bytes with the rollback. Reservations are tracked without a quota as well.
        var quota = await quotaPolicy.QuotaBytesAsync(cancellationToken);
        if (await quotas.TryReserveAsync(organizationId, declaredSize, quota, cancellationToken) is not { } counted)
        {
            var usage = new QuotaUsage(await quotas.CountedBytesAsync(organizationId, cancellationToken), quota);
            LogQuotaRefused(logger, organizationId, accountId);
            return StartOutcome.QuotaRefused(QuotaExceeded, usage);
        }

        var fileId = ids.NewId();
        var file = new NewFile(fileId, organizationId, accountId, conversation, normalizedName, declaredSize, type.ContentType, type.Kind, StorageKey(organizationId, fileId), now);
        await files.AddAsync(file, cancellationToken);

        var expiresAt = WholeSeconds(now) + UploadUrlLifetime;
        var upload = await storageProvider.ForOrganization(organizationId).CreateUploadAsync(file.StorageKey, declaredSize, type.ContentType, DownloadDisposition.For(normalizedName), expiresAt, cancellationToken);
        LogStarted(logger, fileId, organizationId, accountId, declaredSize);
        return StartOutcome.Started(new StartedUpload(fileId, upload.Url, upload.Headers, expiresAt, quota is { } limit ? new QuotaUsage(counted, limit) : null));
    }

    public async Task<Result<FileRecord>> CompleteAsync(Guid accountId, Guid fileId, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        // Only the uploader completes; anyone else learns nothing (the same answer as for an unknown file).
        if (await files.FindAsync(organizationId, fileId, cancellationToken) is not { } file || file.UploaderAccountId != accountId)
        {
            return NotFound;
        }

        if (file.Status != FileStatus.Pending)
        {
            // A repeat after a lost answer gets the stored file (scanning, or already through the scan); refused and removed uploads stay unknown.
            return file.Status is FileStatus.Scanning or FileStatus.Ready ? file : NotFound;
        }

        var storage = storageProvider.ForOrganization(organizationId);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(CompletionStorageBudget);
        var storageToken = budget.Token;
        var storedSize = await storage.GetSizeAsync(file.StorageKey, storageToken);
        if (storedSize is null)
        {
            // Not uploaded yet: the upload can still be made while its URL is valid.
            return UploadIncomplete;
        }

        if (storedSize != file.Size)
        {
            // The object is removed, so the upload can be made again with the right content while its URL is valid.
            await storage.DeleteAsync(file.StorageKey, storageToken);
            LogRefused(logger, fileId, organizationId, "size");
            return UploadIncomplete;
        }

        if (!FileTypes.TryGet(file.DeclaredType, out var declared))
        {
            throw new InvalidOperationException("A stored file has a content type that is no longer allowed.");
        }

        var head = new byte[(int)Math.Min(FileTypes.SniffLength, file.Size)];
        var read = await storage.ReadStartAsync(file.StorageKey, head, storageToken);
        if (FileTypes.Confirm(declared, head.AsSpan(0, read)) is not { } confirmed)
        {
            await storage.DeleteAsync(file.StorageKey, storageToken);
            LogRefused(logger, fileId, organizationId, "type");
            return TypeMismatch;
        }

        // The file is unusable until the worker's malware scan answers (flow 6, step 3): it stays scanning, and the
        // scan never fails open.
        if (!await files.MarkScanningAsync(organizationId, fileId, confirmed.ContentType, confirmed.Kind, cancellationToken))
        {
            // A concurrent completion won; answer with what it stored.
            return await files.FindAsync(organizationId, fileId, cancellationToken) is { Status: FileStatus.Scanning or FileStatus.Ready } stored ? stored : NotFound;
        }

        LogCompleted(logger, fileId, organizationId, file.Size);
        return file with { DetectedType = confirmed.ContentType, Kind = confirmed.Kind, Status = FileStatus.Scanning };
    }

    /// <summary>A short-lived signed URL, after checking access again: every download asks anew, so revoked access is refused at once.</summary>
    public async Task<Result<FileDownload>> DownloadAsync(Guid accountId, Guid fileId, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        var found = await files.FindAsync(organizationId, fileId, cancellationToken);
        // The uploader may learn that the scan is still running; everyone else gets the usual answer.
        if (found is { Status: FileStatus.Scanning } scanning
            && scanning.UploaderAccountId == accountId
            && await access.CanPostAsync(organizationId, scanning.ConversationId, accountId, cancellationToken))
        {
            LogDownloadRefused(logger, fileId, organizationId, accountId);
            return ScanPending;
        }

        if (found is not { } file
            || !await access.CanDownloadAsync(organizationId, file, accountId, cancellationToken))
        {
            LogDownloadRefused(logger, fileId, organizationId, accountId);
            return NotFound;
        }

        var expiresAt = WholeSeconds(timeProvider.GetUtcNow()) + DownloadUrlLifetime;
        var url = await storageProvider.ForOrganization(organizationId)
            .CreateDownloadUrlAsync(file.StorageKey, file.DetectedType ?? FileTypes.OctetStream, !file.DispositionStored, expiresAt, cancellationToken);
        LogDownload(logger, fileId, organizationId, accountId);
        return new FileDownload(url, expiresAt);
    }

    /// <summary>
    /// A short-lived signed URL of a thumbnail (flow 6, steps 3 and 5): the same access check as the download, asked anew on every request. A width that is not 64 or 360, a file
    /// that is not downloadable by the caller and a file without that thumbnail (not made yet, never possible, or failed) all answer <c>files.not_found</c>; the signed URL shows
    /// the object inline as <c>image/webp</c>.
    /// </summary>
    public async Task<Result<FileDownload>> ThumbnailAsync(Guid accountId, Guid fileId, int width, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        if (!ThumbnailSizes.IsValid(width)
            || await files.FindAsync(organizationId, fileId, cancellationToken) is not { Kind: FileKind.Image } file
            || !await access.CanDownloadAsync(organizationId, file, accountId, cancellationToken)
            || await files.FindThumbnailKeyAsync(organizationId, fileId, width, cancellationToken) is not { } key)
        {
            LogDownloadRefused(logger, fileId, organizationId, accountId);
            return NotFound;
        }

        var expiresAt = WholeSeconds(timeProvider.GetUtcNow()) + DownloadUrlLifetime;
        var url = await storageProvider.ForOrganization(organizationId).CreateThumbnailUrlAsync(key, expiresAt, cancellationToken);
        LogThumbnail(logger, fileId, organizationId, accountId, width);
        return new FileDownload(url, expiresAt);
    }

    /// <summary>
    /// Deletes a file (flow 6, step 6): its uploader, or someone with <c>files.remove-others-public</c> for an attached file of a public channel
    /// (<see cref="FileAccessCheck.CanDeleteAsync"/>). The row becomes <c>deleted</c> at once, so no download works from then on, and the object is
    /// removed by a job within the hour. A file a message carries tells Messaging through <c>files.file-deleted.v1</c> (written in the same
    /// transaction), which removes the attachment from the message. Deleting a deleted file is <c>404</c>, like an unknown one.
    /// </summary>
    public async Task<Result> DeleteAsync(Guid accountId, Guid fileId, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        if (await files.FindAsync(organizationId, fileId, cancellationToken) is not { Status: FileStatus.Pending or FileStatus.Scanning or FileStatus.Ready or FileStatus.Attached } file
            || !await access.CanDeleteAsync(organizationId, file, accountId, cancellationToken))
        {
            return NotFound;
        }

        var now = StoredTime.Now(timeProvider);
        if (await files.MarkDeletedAsync(organizationId, fileId, now, cancellationToken) is not { Done: true } marked)
        {
            // A concurrent delete, a rejection or a message delete won: the file is gone either way.
            return NotFound;
        }

        await outbox.AddAsync(new FileDeleted(ids.NewId(), organizationId, now, fileId, marked.MessageId), cancellationToken);
        LogDeleted(logger, fileId, organizationId, accountId);
        return Result.Success;
    }

    /// <summary>The storage key: ids only, so no name appears in keys or URLs (flow 6, step 1).</summary>
    internal static string StorageKey(Guid organizationId, Guid fileId) => $"{organizationId:D}/{fileId:D}";

    /// <summary>Signed URLs count their lifetime from a signing time in whole seconds; this keeps it at the lifetime, never above.</summary>
    private static DateTimeOffset WholeSeconds(DateTimeOffset time) => new(time.UtcTicks - (time.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids and sizes only: never the name or content.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Upload {FileId} of {Size} bytes started in organization {OrganizationId} by account {AccountId}.")]
    private static partial void LogStarted(ILogger logger, Guid fileId, Guid organizationId, Guid accountId, long size);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Upload {FileId} of {Size} bytes completed in organization {OrganizationId}.")]
    private static partial void LogCompleted(ILogger logger, Guid fileId, Guid organizationId, long size);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Completion of upload {FileId} in organization {OrganizationId} refused: the {Check} check failed; the object was deleted.")]
    private static partial void LogRefused(ILogger logger, Guid fileId, Guid organizationId, string check);

    [LoggerMessage(EventId = 6, Level = LogLevel.Information, Message = "Upload start refused by the upload limits in organization {OrganizationId} for account {AccountId}.")]
    private static partial void LogRateLimited(ILogger logger, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 8, Level = LogLevel.Information, Message = "Upload start refused by the file quota in organization {OrganizationId} for account {AccountId}.")]
    private static partial void LogQuotaRefused(ILogger logger, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "Download of file {FileId} in organization {OrganizationId} signed for account {AccountId}.")]
    private static partial void LogDownload(ILogger logger, Guid fileId, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 9, Level = LogLevel.Debug, Message = "Thumbnail of {Width} pixels of file {FileId} in organization {OrganizationId} signed for account {AccountId}.")]
    private static partial void LogThumbnail(ILogger logger, Guid fileId, Guid organizationId, Guid accountId, int width);

    [LoggerMessage(EventId = 7, Level = LogLevel.Information, Message = "File {FileId} in organization {OrganizationId} deleted by account {AccountId}.")]
    private static partial void LogDeleted(ILogger logger, Guid fileId, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Download of file {FileId} in organization {OrganizationId} refused for account {AccountId}.")]
    private static partial void LogDownloadRefused(ILogger logger, Guid fileId, Guid organizationId, Guid accountId);
}
