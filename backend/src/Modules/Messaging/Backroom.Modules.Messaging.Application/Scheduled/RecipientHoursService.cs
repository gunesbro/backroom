using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Presence.Contracts;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// <c>GET .../dms/{id}/recipient-hours</c> (docs/contracts/phase-2.md, "Server details (step 18)"): for each other open member of a DM or group DM, whether it is outside working
/// hours where they are, their local time and when working hours next start. The time zone comes from the cell's copy of the person's status (Presence) and is
/// never part of the answer. Behind <c>Features:DirectMessages</c>. A person who is not a member of the conversation, and a conversation that is no DM, get the
/// same 404 as an unknown one. A read: no write, no lock; two statements (the participants, the zones) and one Valkey round trip.
/// </summary>
internal sealed class RecipientHoursService(
    IConversationStore conversations,
    IAccountTimeZones zones,
    DirectMessagesFeature feature,
    IOrganizationContext context,
    TimeProvider timeProvider)
{
    public async Task<Result<IReadOnlyList<RecipientHours>>> GetAsync(Guid accountId, Guid conversationId, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return DirectMessageService.Unavailable;
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        var access = await conversations.FindAsync(organizationId, conversationId, accountId, cancellationToken);
        if (access is not { CanRead: true, IsMember: true } || access.Kind is not (ConversationKinds.Dm or ConversationKinds.GroupDm))
        {
            return MessageService.ConversationNotFound;
        }

        // The other open members, at most 8, by account id.
        var others = await conversations.ListParticipantsAsync(organizationId, conversationId, accountId, cancellationToken);
        var known = others.Count == 0 ? new Dictionary<Guid, string>() : await zones.ReadAsync(others, cancellationToken);
        var now = timeProvider.GetUtcNow();
        return Result<IReadOnlyList<RecipientHours>>.Success(
            [.. others.Select(other => OffHours.Evaluate(other, known.GetValueOrDefault(other), now))]);
    }
}
