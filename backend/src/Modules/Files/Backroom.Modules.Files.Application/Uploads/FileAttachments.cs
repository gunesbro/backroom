using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>Messaging's view of files (<see cref="IFileAttachments"/>): conditional statements in the request's unit of work.</summary>
internal sealed class FileAttachments(IFileStore files) : IFileAttachments
{
    private const int MaxDescribe = 1000;

    public async Task<IReadOnlyList<FileAttachment>?> AttachAsync(
        Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, DateTimeOffset sharedAt, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conversationIds);
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fileIds.Count, IFileAttachments.MaxPerMessage);
        if (fileIds.Count == 0)
        {
            return [];
        }

        if (fileIds.Distinct().Count() != fileIds.Count)
        {
            return null;
        }

        // The statement attaches only rows that match every condition; all or nothing is decided by the count (the caller rolls the request back on null).
        var attached = await files.AttachAsync(organizationId, uploaderAccountId, conversationIds, messageId, sharedAt, fileIds, cancellationToken);
        if (attached.Count != fileIds.Count)
        {
            return null;
        }

        var byId = attached.ToDictionary(file => file.FileId);
        return [.. fileIds.Select(id => byId[id])];
    }

    public async Task<IReadOnlyList<FileAttachment>> DescribeAsync(Guid organizationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fileIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fileIds.Count, MaxDescribe);
        return fileIds.Count == 0 ? [] : await files.DescribeAsync(organizationId, fileIds, cancellationToken);
    }

    public Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken) =>
        files.ReleaseAsync(organizationId, messageId, at, cancellationToken);
}
