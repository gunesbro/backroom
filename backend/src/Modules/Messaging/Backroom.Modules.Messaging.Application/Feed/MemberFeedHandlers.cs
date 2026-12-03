using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>messaging.conversation-member-added.v1</c> → an <c>added</c> row for the person who was added (docs/contracts/phase-2.md,
/// "Server details (step 13)"). Not when they joined or created it themselves, not for a 1:1 DM (opening one is not adding someone; its
/// first message is the notice), not if they cannot read the conversation any more.
/// </summary>
internal sealed class MemberAddedFeedHandler(IFeedStore store, IConversationReadAccess conversations, FeedWriter writer)
    : IIntegrationEventHandler<ConversationMemberAdded>
{
    public async Task HandleAsync(ConversationMemberAdded integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var organizationId = integrationEvent.OrgId;
        IEnumerable<FeedEntry> entries = [];
        if (integrationEvent.AccountId != integrationEvent.ActorAccountId
            && await store.ConversationKindAsync(organizationId, integrationEvent.ConversationId, cancellationToken) is { } kind
            && kind is not (ConversationKinds.Dm or ConversationKinds.Thread)
            && (await conversations.ReadersAsync(organizationId, integrationEvent.ConversationId, [integrationEvent.AccountId], cancellationToken)).Count > 0)
        {
            entries = [new FeedEntry(integrationEvent.AccountId, ActivityKinds.Added)];
        }

        await writer.WriteAsync(
            organizationId, integrationEvent.EventId, entries, integrationEvent.ConversationId, null, integrationEvent.ActorAccountId, cancellationToken);
    }
}

/// <summary>
/// <c>messaging.conversation-member-removed.v1</c> → a <c>removed</c> row for the person whose membership ended (docs/contracts/phase-2.md,
/// "Server details (step 13)"; ADR 0011, "Removal from a conversation"): clients delete the conversation's content from their cache. Not when
/// they left themselves, not if they are not an active organization member, not if they are a member again by now. The row names the
/// conversation they already knew and holds nothing else; it announces nothing to Notifications.
/// </summary>
internal sealed class MemberRemovedFeedHandler(IConversationReadAccess conversations, IOrganizationMembershipCheck members, FeedWriter writer)
    : IIntegrationEventHandler<ConversationMemberRemoved>
{
    public async Task HandleAsync(ConversationMemberRemoved integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var organizationId = integrationEvent.OrgId;
        IEnumerable<FeedEntry> entries = [];
        if (integrationEvent.AccountId != integrationEvent.ActorAccountId
            && await members.IsActiveMemberAsync(integrationEvent.AccountId, cancellationToken)
            && !await conversations.IsMemberAsync(organizationId, integrationEvent.ConversationId, integrationEvent.AccountId, cancellationToken))
        {
            entries = [new FeedEntry(integrationEvent.AccountId, ActivityKinds.Removed)];
        }

        await writer.WriteAsync(
            organizationId, integrationEvent.EventId, entries, integrationEvent.ConversationId, null, integrationEvent.ActorAccountId, cancellationToken);
    }
}
