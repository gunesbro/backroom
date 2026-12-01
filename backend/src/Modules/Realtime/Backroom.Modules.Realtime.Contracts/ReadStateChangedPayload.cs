using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The person's read state of a conversation changed (docs/contracts/phase-2.md, "Live events" and flow 3 "Read state"), sent to that
/// person's own account group only, so all their devices (the one that made the change too) adopt it. Ids and numbers only.
/// </summary>
/// <param name="AccountId">The person whose read state it is; also the group the event goes to.</param>
/// <param name="Epoch">The cell epoch <paramref name="LastReadSeq"/> belongs to.</param>
[MessagePackObject]
public sealed record ReadStateChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("lastReadSeq")] long LastReadSeq,
    [property: Key("version")] long Version,
    [property: Key("epoch")] string Epoch);
