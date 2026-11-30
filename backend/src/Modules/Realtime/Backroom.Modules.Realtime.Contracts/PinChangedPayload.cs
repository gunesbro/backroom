using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A message was pinned or unpinned (docs/contracts/phase-2.md, "Live events"), sent to the conversation's group: the message's new
/// change number (<paramref name="VersionSeq"/>) and the conversation's (<paramref name="ChangeSeq"/>, the same number for a pin change).
/// It does not say which way the pin went: clients read the pin list.
/// </summary>
/// <param name="Epoch">The cell epoch the numbers belong to.</param>
[MessagePackObject]
public sealed record PinChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("messageId")] Guid MessageId,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("changeSeq")] long ChangeSeq,
    [property: Key("epoch")] string Epoch);
