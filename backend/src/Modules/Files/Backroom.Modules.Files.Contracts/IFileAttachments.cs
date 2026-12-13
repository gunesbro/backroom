namespace Backroom.Modules.Files.Contracts;

/// <summary>
/// What Messaging does with files (docs/contracts/phase-2.md, flow 6, steps 4 and 6; "Modules": Messaging → Files). All calls run in the
/// current unit of work, which row-level security limits to the entered organization, so a send attaches its files in the
/// same transaction as the message and a delete releases them in the same transaction as the tombstone.
/// </summary>
public interface IFileAttachments
{
    /// <summary>The most files one message carries.</summary>
    public const int MaxPerMessage = 10;

    /// <summary>
    /// Attaches the files to the message: all of them must be ready, unattached files uploaded by <paramref name="uploaderAccountId"/>
    /// to one of <paramref name="conversationIds"/> (the message's conversation and, for a thread reply, its parent). One conditional
    /// statement, so a concurrent attach of the same file by another message makes this one fail. <paramref name="sharedAt"/> is the message's creation time: the Files tab lists and pages by it, so it stops exactly where the plan's history boundary does. Returns the attached files (in the order of
    /// <paramref name="fileIds"/>), or <see langword="null"/> and
    /// changes nothing when one of the files is not such a file (unknown, someone else's, pending, scanning, rejected, already attached
    /// or deleted); the caller answers <c>400 messaging.attachment_invalid</c> without saying which. <paramref name="fileIds"/> has
    /// distinct ids, at most <see cref="MaxPerMessage"/>.
    /// </summary>
    Task<IReadOnlyList<FileAttachment>?> AttachAsync(
        Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, DateTimeOffset sharedAt, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken);

    /// <summary>
    /// The files among <paramref name="fileIds"/> that are still attached (a deleted file is left out), in one statement, at most 1,000 ids.
    /// Names are for display only.
    /// </summary>
    Task<IReadOnlyList<FileAttachment>> DescribeAsync(Guid organizationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken);

    /// <summary>
    /// The message was deleted: its attached files become deleted and their objects are removed by a job within the hour. Returns how many
    /// files were released.
    /// </summary>
    Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>An attached file as a message shows it (docs/contracts/phase-2.md, "Live events": <c>MessagePosted.v2</c>).</summary>
public sealed record FileAttachment(Guid FileId, string Name, long Size, FileKind Kind, bool HasThumbnail);
