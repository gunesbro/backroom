using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// An invitation was accepted (docs/contracts/phase-2.md, "Integration events"; promised to the inviter in Phase 1). Messaging's feed
/// writer gives the inviter a feed row. Ids only, no name and no email. The type is called <c>...Event</c> because the control plane's
/// link message of the same purpose is named <c>InvitationAccepted</c> and the connector uses both namespaces.
/// </summary>
public sealed record InvitationAcceptedEvent(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid InvitationId,
    Guid InviterAccountId,
    Guid AccountId) : IIntegrationEvent
{
    public static string EventType => "organization.invitation-accepted.v1";
}
