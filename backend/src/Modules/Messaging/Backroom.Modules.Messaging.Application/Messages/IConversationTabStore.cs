using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>The reads behind a conversation's Links and Files tabs (Phase 2 step 25), in the current unit of work, which row-level security limits to the entered organization.</summary>
internal interface IConversationTabStore
{
    /// <summary>
    /// The conversation's links after the cursor (<paramref name="afterCreatedAt"/>, <paramref name="afterMessageId"/>, <paramref name="afterPosition"/>) in the order
    /// <c>(created_at DESC, message_id DESC, position ASC)</c>, at most <paramref name="count"/>: only links of live messages of the conversation that sit at or above
    /// <paramref name="visibleFromSeq"/> (the plan's boundary number), in one statement; <paramref name="createdFloor"/> is a lower bound on the link's time that only
    /// lets the scan stop at the boundary (it never admits a row the number refuses).
    /// </summary>
    Task<IReadOnlyList<LinkRow>> ListLinksAsync(
        Guid organizationId, Guid conversationId, DateTimeOffset afterCreatedAt, Guid afterMessageId, int afterPosition, int count, long visibleFromSeq, DateTimeOffset createdFloor, CancellationToken cancellationToken);

    /// <summary>The files among <paramref name="fileIds"/> that a live message of the conversation (or of a thread of it) carries and the plan does not hide: one statement.</summary>
    Task<IReadOnlyList<ListableFile>> FilterFilesAsync(
        Guid organizationId, Guid conversationId, IReadOnlyCollection<Guid> fileIds, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);
}

/// <summary>One link of the Links tab: the address as the message stores it, the host, the message and its author.</summary>
internal sealed record LinkRow(Guid MessageId, int Position, string Url, string Host, DateTimeOffset CreatedAt, Guid AuthorAccountId);
