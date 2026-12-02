using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A message's reactions changed (docs/contracts/phase-2.md, "Live events"), sent to the conversation's group: the whole new
/// summary of the message (<paramref name="Reactions"/>, empty when the last reaction went), the message's new change number
/// (<paramref name="VersionSeq"/>) and the conversation's (<paramref name="ChangeSeq"/>, the same number for a reaction). No
/// <c>reactedByMe</c>: the client fills it from its own state.
/// </summary>
/// <param name="Epoch">The cell epoch the numbers belong to.</param>
/// <param name="ThreadId">Set when the message is a reply in a thread (Phase 2 step 12): the thread's conversation id. <c>ConversationId</c> is then the
/// thread's parent (thread events go to the parent's group) and the numbers are the thread's own. Absent for every other message.</param>
[MessagePackObject]
public sealed record ReactionsChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("messageId")] Guid MessageId,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("changeSeq")] long ChangeSeq,
    [property: Key("reactions")] IReadOnlyList<LiveReaction> Reactions,
    [property: Key("epoch")] string Epoch,
    [property: Key("threadId")] Guid? ThreadId = null);
