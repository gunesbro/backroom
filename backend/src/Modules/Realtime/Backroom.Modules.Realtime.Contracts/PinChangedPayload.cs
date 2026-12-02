using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A message was pinned or unpinned (docs/contracts/phase-2.md, "Live events"), sent to the conversation's group: the message's new
/// change number (<paramref name="VersionSeq"/>) and the conversation's (<paramref name="ChangeSeq"/>, the same number for a pin change).
/// <paramref name="Pinned"/> is who pinned it and when after a pin and <see langword="null"/> after an unpin, so clients need not read the pin list.
/// </summary>
/// <param name="Epoch">The cell epoch the numbers belong to.</param>
/// <param name="ThreadId">Set when the message is a reply in a thread (Phase 2 step 12): the thread's conversation id. <c>ConversationId</c> is then the
/// thread's parent (thread events go to the parent's group) and the numbers are the thread's own. Absent for every other message.</param>
[MessagePackObject]
public sealed record PinChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("messageId")] Guid MessageId,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("changeSeq")] long ChangeSeq,
    [property: Key("pinned")] LivePin? Pinned,
    [property: Key("epoch")] string Epoch,
    [property: Key("threadId")] Guid? ThreadId = null);
