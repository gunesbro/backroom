using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A poll changed: a vote was cast, changed or withdrawn, or the poll was closed (docs/contracts/phase-2.md, "Live events"), sent to the conversation's group.
/// It carries no count, no option and no voter, because what a reader may see depends on the reader (results visibility, anonymous polls): clients read
/// <c>GET /polls/{messageId}</c>. <paramref name="VersionSeq"/> is the poll message's new change number and <paramref name="ChangeSeq"/> the conversation's (the same number).
/// </summary>
/// <param name="Epoch">The cell epoch the numbers belong to.</param>
[MessagePackObject]
public sealed record PollChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("messageId")] Guid MessageId,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("changeSeq")] long ChangeSeq,
    [property: Key("epoch")] string Epoch);
