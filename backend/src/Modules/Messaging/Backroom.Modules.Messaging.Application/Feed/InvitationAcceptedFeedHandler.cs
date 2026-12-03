using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>organization.invitation-accepted.v1</c> → an <c>invitation_accepted</c> row for the inviter (docs/contracts/phase-1.md, flow 3;
/// docs/contracts/phase-2.md, "Server details (step 13)"), with the accepting account as the actor and no conversation or message. Not
/// when the inviter is not an active organization member any more. Organization's transaction cannot write <c>feed_pending</c>, so this
/// row is not covered by it.
/// </summary>
internal sealed class InvitationAcceptedFeedHandler(IOrganizationMembershipCheck members, FeedWriter writer)
    : IIntegrationEventHandler<InvitationAcceptedEvent>
{
    public async Task HandleAsync(InvitationAcceptedEvent integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        IEnumerable<FeedEntry> entries = [];
        if (integrationEvent.InviterAccountId != integrationEvent.AccountId
            && await members.IsActiveMemberAsync(integrationEvent.InviterAccountId, cancellationToken))
        {
            entries = [new FeedEntry(integrationEvent.InviterAccountId, ActivityKinds.InvitationAccepted)];
        }

        await writer.WriteAsync(
            integrationEvent.OrgId, integrationEvent.EventId, entries, null, null, integrationEvent.AccountId, cancellationToken, requiresPending: false);
    }
}
