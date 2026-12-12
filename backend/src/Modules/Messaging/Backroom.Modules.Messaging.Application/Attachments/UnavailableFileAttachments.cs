using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Messaging.Application.Attachments;

/// <summary>
/// Registered where Files is not (a host without <c>Features:Files</c>): attachments are then off too (<see cref="AttachmentsFeature"/> is checked before every
/// call), so reaching this is a configuration fault and says so, instead of silently accepting files nobody stores.
/// </summary>
internal sealed class UnavailableFileAttachments : IFileAttachments
{
    private const string Message = "Features:Attachments needs Features:Files on the same host.";

    public Task<IReadOnlyList<FileAttachment>?> AttachAsync(
        Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, DateTimeOffset sharedAt, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(Message);

    public Task<IReadOnlyList<FileAttachment>> DescribeAsync(Guid organizationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken) =>
        throw new InvalidOperationException(Message);

    // Without the Files module no message can carry a file, so a delete has nothing to release (it is called whatever the flag says).
    public Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken) => Task.FromResult(0);
}
