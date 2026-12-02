using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// A message was posted (docs/contracts/phase-1.md, "Integration events"; extended additively by docs/contracts/phase-2.md, "Integration
/// events"). It carries ids only, never the text: search and notifications read the message through their own permission check.
/// <para>
/// For a reply in a thread (Phase 2 step 12) <paramref name="ChannelId"/> is the thread's parent conversation and
/// <paramref name="ConversationKind"/> the parent's kind (the same as the live <c>MessagePosted.v2</c>), <paramref name="ThreadId"/> the
/// thread and <paramref name="Seq"/> the reply's place in the thread. When the reply was also sent to the channel,
/// <paramref name="BroadcastMessageId"/> names the channel's reference row, which writes no event of its own.
/// </para>
/// </summary>
/// <param name="ConversationKind">One of <see cref="ConversationKinds"/>; <see langword="null"/> only in events written before step 12.</param>
/// <param name="Seq">The message's sequence number in its own conversation; 0 only in events written before step 12.</param>
/// <param name="ReplyToAuthorAccountId">The author of the quoted message of a reply with quote, if any.</param>
public sealed record MessagePosted(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid ChannelId,
    Guid MessageId,
    Guid AuthorAccountId,
    DateTimeOffset CreatedAt,
    string? ConversationKind = null,
    long Seq = 0,
    Guid? ThreadId = null,
    Guid? ReplyToAuthorAccountId = null,
    Guid? BroadcastMessageId = null) : IIntegrationEvent
{
    public static string EventType => "messaging.message-posted.v1";
}
