using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// Operations changed the organization's plan limits and this cell applied the change (docs/contracts/phase-2.md, flow 12). Written in the
/// unit of work that stores the limits, only for a newer version. Realtime turns it into <c>HistoryBoundaryChanged</c>; the Audit module
/// (step 32) records it as <c>organization.limits-changed</c> with the actor "operations" (<see cref="Actor"/>) and no operator identity, which
/// the cell does not know. Realtime sends <c>HistoryBoundaryChanged</c> only when <see cref="HistoryChanged"/> (the visible history days differ from the stored ones before this change), so a quota-only change does not make clients resync. It carries the limits and no message content; the visible-from moment is not part of it (it is computed).
/// </summary>
public sealed record OrganizationLimitsChangedEvent(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    int? VisibleHistoryDays,
    long? FileQuotaBytes,
    long Version,
    bool HistoryChanged) : IIntegrationEvent
{
    /// <summary>Who changed them: always operations, never a member of the organization.</summary>
    public string Actor { get; init; } = "operations";

    public static string EventType => "organization.limits-changed.v1";
}
