using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The person marked everything read (docs/contracts/phase-2.md, "Live events" and flow 3, step 11): one event to their own account group
/// in place of one <c>ReadStateChanged</c> per conversation; clients refetch the conversation list. Ids only.
/// </summary>
/// <param name="AccountId">The person; also the group the event goes to.</param>
/// <param name="Epoch">The cell epoch of the read states the client refetches.</param>
[MessagePackObject]
public sealed record ReadStatesResetPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("epoch")] string Epoch);
