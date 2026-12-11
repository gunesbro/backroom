using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>The <c>files.files</c> table, in the request's unit of work; row-level security limits it to the entered organization.</summary>
internal interface IFileStore
{
    Task AddAsync(NewFile file, CancellationToken cancellationToken);

    Task<FileRecord?> FindAsync(Guid organizationId, Guid fileId, CancellationToken cancellationToken);

    /// <summary>Moves a pending upload to scanning with the confirmed type (the malware scan decides ready or rejected); false if it was no longer pending.</summary>
    Task<bool> MarkScanningAsync(Guid organizationId, Guid fileId, string detectedType, FileKind kind, CancellationToken cancellationToken);

    /// <summary>
    /// Attaches the ready, unattached files of the uploader to the message in one conditional statement; returns the rows that changed
    /// (the caller compares their number with the number of ids).
    /// </summary>
    Task<IReadOnlyList<FileAttachment>> AttachAsync(Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken);

    /// <summary>The attached files among the ids, with what a message shows of them; thumbnails come with step 25.</summary>
    Task<IReadOnlyList<FileAttachment>> DescribeAsync(Guid organizationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken);

    /// <summary>Marks the message's attached files deleted; returns how many.</summary>
    Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Marks one file deleted when it is still pending, scanning, ready or attached; <see langword="false"/> if it was not (a concurrent delete, a rejection).</summary>
    Task<bool> MarkDeletedAsync(Guid organizationId, Guid fileId, DateTimeOffset at, CancellationToken cancellationToken);
}
