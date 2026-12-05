using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// <c>messaging.scheduled-message-due.v1</c> → the scheduled message is sent as its author (docs/contracts/phase-2.md, "Server details (step 18)"). Runs in the
/// consumer's unit of work, which has entered the event's organization, and does what a send does: the row is locked (so a change or a delete by its author is either
/// done before or finds nothing), its time is checked again (an edit may have moved it), the author must still be an active member, and the message goes through
/// <see cref="MessageService"/>, which rechecks access, membership, the archive and the body. A refusal is undone to a savepoint and recorded on the draft
/// (<c>failed</c>, with a reason code) and as a <c>scheduled_failed</c> feed row for the author (ids only, behind <c>Features:ActivityFeed</c>); it never
/// throws, so a draft that can never be sent is not retried. Only infrastructure faults throw (the delivery is retried; the message id is the scheduled
/// row's id, so nothing is sent twice). Success deletes the row: the content leaves with it. The live <c>ScheduledChanged</c> goes to the author's own account group after the commit.
/// </summary>
internal sealed partial class ScheduledMessageDueHandler(
    IScheduledStore store,
    ScheduledMessageSender sender,
    IOrganizationMembershipCheck members,
    FeedWriter feedWriter,
    ActivityFeed activityFeed,
    AfterCommitLiveEvents liveEvents,
    AfterCommitActions afterCommit,
    TimeProvider timeProvider,
    ILogger<ScheduledMessageDueHandler> logger) : IIntegrationEventHandler<ScheduledMessageDue>
{
    private const string Savepoint = "scheduled_send";

    public async Task HandleAsync(ScheduledMessageDue integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        var organizationId = integrationEvent.OrgId;
        var locked = await store.LockForDispatchAsync(organizationId, integrationEvent.ScheduledId, cancellationToken);
        if (integrationEvent.GaveUp)
        {
            // Only the event the job wrote when it gave up on this very row counts: failed as delivery_failed at the event's own time. Anything else is stale or forged and does nothing.
            if (locked is { Status: ScheduledStatus.Failed, FailureCode: ScheduledMessageSender.DeliveryFailed, FailedAt: { } failedAt } gaveUp
                && (failedAt - integrationEvent.OccurredAt).Duration() < TimeSpan.FromMilliseconds(1))
            {
                await AnnounceFailureAsync(organizationId, integrationEvent.EventId, gaveUp, ScheduledMessageSender.DeliveryFailed, cancellationToken);
            }

            return;
        }

        if (locked is not { Status: ScheduledStatus.Pending, ClaimedUntil: not null } row)
        {
            // Sent, deleted or failed meanwhile (a repeated event, or the author acted first), or never claimed by the job (a forged event): nothing to do.
            return;
        }

        var now = StoredTime.Now(timeProvider);
        if (row.SendAt > now)
        {
            // Its author moved it to a later time while the event was on its way.
            await store.ReleaseClaimAsync(organizationId, row.Id, cancellationToken);
            return;
        }

        string? failure = null;
        if (!await members.IsActiveMemberAsync(row.AccountId, cancellationToken))
        {
            failure = "not_an_organization_member";
        }
        else
        {
            await store.SaveAsync(Savepoint, cancellationToken);
            var sent = await sender.SendAsync(row, cancellationToken);
            if (sent.IsSuccess)
            {
                await store.DeleteAsync(organizationId, row.Id, cancellationToken);
                AnnounceChange(organizationId, row);
                LogSent(logger, row.Id, organizationId, row.AccountId);
                return;
            }

            // A cell that has not confirmed its epoch hands out no numbers yet: a fault of the moment, so the delivery is retried.
            if (sent.Error == MessageService.EpochUnconfirmed)
            {
                throw new InvalidOperationException("The cell has not confirmed its epoch.");
            }

            // Whatever the refused send wrote before it refused (a thread, a sequence number) is undone; the draft stays.
            await store.RollbackToAsync(Savepoint, cancellationToken);
            failure = ScheduledMessageSender.FailureCode(sent.Error);
        }

        await store.MarkFailedAsync(organizationId, row.Id, failure, now, cancellationToken);
        await AnnounceFailureAsync(organizationId, integrationEvent.EventId, row, failure, cancellationToken);
    }

    private async Task AnnounceFailureAsync(Guid organizationId, Guid eventId, ScheduledEntry row, string failure, CancellationToken cancellationToken)
    {
        if (activityFeed.Enabled)
        {
            await feedWriter.WriteAsync(
                organizationId, eventId, [new FeedEntry(row.AccountId, ActivityKinds.ScheduledFailed)], row.ConversationId, row.Id,
                row.AccountId, cancellationToken, requiresPending: false);
        }

        AnnounceChange(organizationId, row);
        LogFailed(logger, row.Id, organizationId, row.AccountId, failure);
    }

    private void AnnounceChange(Guid organizationId, ScheduledEntry row)
    {
        // The send path queued its own events; one flush after the commit announces them all (the consumer host runs the after-commit actions).
        liveEvents.Add(new ScheduledChangedPayload(organizationId, row.AccountId, row.Id));
        afterCommit.Add(liveEvents.FlushAsync);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Scheduled message {ScheduledId} of organization {OrganizationId} was sent for account {AccountId}.")]
    private static partial void LogSent(ILogger logger, Guid scheduledId, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Scheduled message {ScheduledId} of organization {OrganizationId} for account {AccountId} failed: {FailureCode}.")]
    private static partial void LogFailed(ILogger logger, Guid scheduledId, Guid organizationId, Guid accountId, string failureCode);
}
