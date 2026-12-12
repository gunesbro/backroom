using Backroom.Modules.Files.Contracts;

namespace Backroom.Modules.Files.Application.Tabs;

/// <summary>The Files tab's candidates, in the request's unit of work; row-level security limits it to the entered organization.</summary>
internal interface IConversationFileStore
{
    /// <summary>
    /// The attached files uploaded to the conversation after the cursor (<paramref name="afterCreatedAt"/>, <paramref name="afterId"/>) in the order
    /// <c>(created_at DESC, id DESC)</c>, at most <paramref name="count"/>, of one kind and one uploader when given. <paramref name="createdFloor"/> only lets the walk
    /// stop where nothing can be visible any more. Ids, the uploader and the time: names come from the description of the page's files.
    /// </summary>
    Task<IReadOnlyList<FileTabRow>> ListAsync(
        Guid organizationId, Guid conversationId, FileKind? kind, Guid? uploaderAccountId, DateTimeOffset afterCreatedAt, Guid afterId, DateTimeOffset createdFloor, int count, CancellationToken cancellationToken);
}

/// <summary>A candidate of the Files tab.</summary>
internal sealed record FileTabRow(Guid FileId, Guid UploaderAccountId, DateTimeOffset CreatedAt);
