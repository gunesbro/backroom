using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The person's sidebar sections changed (docs/contracts/phase-2.md, "Server details (step 17)"): sent to their own account group only;
/// clients refetch <c>GET /sidebar/sections</c>. Ids only, never a section name.
/// </summary>
[MessagePackObject]
public sealed record SidebarSectionsChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId);
