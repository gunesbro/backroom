using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// <c>organization.member-removed.v1</c> → every scheduled draft of the person in that organization is erased (docs/contracts/phase-2.md, "Server details (step 18)"):
/// a person who is no longer a member sends nothing, and their content must not stay. Runs whatever the scheduled-messages flag says (erasing is never behind a
/// flag). Idempotent: a repeated event finds nothing. At most 200 rows per person.
/// </summary>
internal sealed class ScheduledMemberRemovedHandler(IScheduledStore store) : IIntegrationEventHandler<MemberRemoved>
{
    public async Task HandleAsync(MemberRemoved integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        await store.DeleteAllOfAccountAsync(integrationEvent.OrgId, integrationEvent.AccountId, cancellationToken);
    }
}
