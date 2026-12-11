using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>messaging.reminder-due.v1</c> → a <c>reminder_due</c> row for the person who set the reminder (docs/contracts/phase-2.md, "Server details (step 18,
/// saved and reminders)"). The reminder job claimed the saved row; this handler, in the organization's own context, checks that the claim still stands
/// (the row is still saved and was claimed at exactly the event's time: a reminder cleared, replaced or claimed again since is not this event's) and that the person may read the message now (the same check as
/// every read: an active organization member of a conversation they can read, a thread's access being its parent's; Owner and Admin roles give
/// nothing; a message the plan hides counts as unreadable, docs/contracts/phase-2.md, flow 12). If so it writes the row and the <c>messaging.activity-added.v1</c> event, which is how Notifications is told; if not the reminder is dropped
/// silently (the saved entry stays, without a reminder). The row names the message's readable conversation and the person themselves as the actor.
/// Ids only, no text in events or logs. Not covered by <c>feed_pending</c>: the job's claim is the mark.
/// </summary>
internal sealed class ReminderDueFeedHandler(
    IFeedStore store, ISavedStore saved, IConversationReadAccess conversations, FeedWriter writer, History.HistoryBoundaries boundaries)
    : IIntegrationEventHandler<ReminderDue>
{
    public async Task HandleAsync(ReminderDue integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var organizationId = integrationEvent.OrgId;
        var accountId = integrationEvent.AccountId;
        var messageId = integrationEvent.MessageId;

        IEnumerable<FeedEntry> entries = [];
        Guid? conversationId = null;
        if (await saved.HasFiredReminderAsync(organizationId, accountId, messageId, integrationEvent.OccurredAt, cancellationToken))
        {
            if (await store.FindMessageAsync(organizationId, messageId, cancellationToken) is { Deleted: false } message
                && (await conversations.ReadersAsync(organizationId, message.ConversationId, [accountId], cancellationToken)).Contains(accountId)
                && !await boundaries.HidesAsync(message.OwnConversationId, message.Seq, cancellationToken))
            {
                entries = [new FeedEntry(accountId, ActivityKinds.ReminderDue)];
                conversationId = message.ConversationId;
            }
            else
            {
                await saved.DropFiredReminderAsync(organizationId, accountId, messageId, integrationEvent.OccurredAt, cancellationToken);
            }
        }

        await writer.WriteAsync(
            organizationId, integrationEvent.EventId, entries, conversationId, entries.Any() ? messageId : null, accountId, cancellationToken, requiresPending: false);
    }
}
