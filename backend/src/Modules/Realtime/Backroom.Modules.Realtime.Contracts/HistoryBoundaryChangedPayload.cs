using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The <c>HistoryBoundaryChanged</c> payload (docs/contracts/phase-2.md, flow 12 and "Live events"), sent to the organization's group when
/// its visible history limit changed. <paramref name="VisibleFrom"/> is the first moment whose messages are visible, computed when the
/// event was handled (<see langword="null"/> when the history is unlimited); the boundary also moves with time, so clients treat it as a
/// signal to rerun sync (after a random delay of 0 to 30 seconds) and never as the authority. It carries no message content.
/// </summary>
[MessagePackObject]
public sealed record HistoryBoundaryChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("visibleFrom")] DateTimeOffset? VisibleFrom);
