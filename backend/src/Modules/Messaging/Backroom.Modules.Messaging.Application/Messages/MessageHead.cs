namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// What an edit, a delete, a reaction or a pin needs to know about a message before it takes the conversation lock.
/// <paramref name="Kind"/> is <c>text</c>, <c>poll</c> or <c>thread_broadcast</c>. <paramref name="ThreadId"/> is the thread of a root
/// (Phase 2 step 12). <paramref name="BroadcastOf"/> is the reply a <c>thread_broadcast</c> row shows. <paramref name="ThreadParentId"/> is
/// set when the message is a reply in a thread: the thread's parent conversation. <paramref name="BroadcastRowId"/> is a reply's reference
/// row in the parent, if it was also sent to the channel. <paramref name="Seq"/> is its number in its conversation (the plan's boundary compares it, Phase 2 step 20). <paramref name="ForwardOfMessageId"/> is the original of a forwarded copy (Phase 2 step 16).
/// </summary>
internal sealed record MessageHead(
    Guid Id,
    Guid ConversationId,
    Guid AuthorAccountId,
    bool Deleted,
    long Seq,
    string Kind = MessageKinds.Text,
    Guid? ThreadId = null,
    Guid? BroadcastOf = null,
    Guid? ThreadParentId = null,
    Guid? BroadcastRowId = null,
    Guid? ForwardOfMessageId = null);
