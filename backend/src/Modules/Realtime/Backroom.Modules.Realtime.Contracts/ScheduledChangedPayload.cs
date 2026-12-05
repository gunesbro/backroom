using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The person's scheduled messages changed (docs/contracts/phase-2.md, "Server details (step 18)"): sent to their own account group only, after a
/// create, edit, delete or "send now" and after the worker sent or failed one; clients refetch <c>GET /scheduled-messages</c>. Ids only, never content.
/// </summary>
[MessagePackObject]
public sealed record ScheduledChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("scheduledId")] Guid ScheduledId);
