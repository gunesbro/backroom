namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// A <c>thread_broadcast</c> row ("also send to channel", Phase 2 step 12): a message of the parent conversation with no content of its own
/// that shows the reply <paramref name="BroadcastOf"/>. <paramref name="ClientMessageId"/> is generated (the client's id belongs to the reply).
/// </summary>
internal sealed record NewBroadcast(
    Guid Id,
    Guid OrgId,
    Guid ConversationId,
    long Seq,
    Guid AuthorAccountId,
    Guid ClientMessageId,
    DateTimeOffset CreatedAt,
    Guid BroadcastOf);
