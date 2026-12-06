using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>
/// <c>messaging.poll-closed.v1</c> → the live <c>PollChanged</c> of a poll the closing job closed (docs/contracts/phase-2.md, "Server details (step 19, polls)").
/// The API publishes <c>PollChanged</c> itself for every change it makes (through <see cref="PollChangeCoalescer"/>); the job has no live channel, so this
/// consumer alone announces the job's close, and nothing is announced twice. It publishes directly, not through the coalescer: a close is one event per
/// poll, never a burst, and the coalescer's map belongs to the app role's process. After the commit, best effort (clients that miss it read the poll when
/// it scrolls into view or on the next sync). Carries no count and no voter; a redelivery is skipped by the consumer's inbox.
/// </summary>
internal sealed partial class PollClosedHandler(ICellEpoch cellEpoch, ILiveEventPublisher live, AfterCommitActions afterCommit, ILogger<PollClosedHandler> logger)
    : IIntegrationEventHandler<PollClosed>
{
    public async Task HandleAsync(PollClosed integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        // A cell that has not confirmed its epoch has no numbers to announce yet: a fault of the moment, so the delivery is retried (the live event
        // is not durable, but the consumer's retry is, and dropping it silently would leave open clients without the change).
        if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } epoch)
        {
            throw new InvalidOperationException("The cell has not confirmed its epoch.");
        }

        var payload = new PollChangedPayload(
            integrationEvent.OrgId, integrationEvent.ConversationId, integrationEvent.MessageId, integrationEvent.VersionSeq, integrationEvent.VersionSeq,
            epoch.ToString(CultureInfo.InvariantCulture));
        afterCommit.Add(token => PublishAsync(payload, token));
    }

    private async Task PublishAsync(PollChangedPayload payload, CancellationToken cancellationToken)
    {
        try
        {
            await live.PublishAsync(payload, cancellationToken);
        }
#pragma warning disable CA1031 // Best effort: the close is committed, a client that misses the live event reads the poll.
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogAnnounceFailed(logger, exception.GetType().Name, payload.OrgId, payload.ConversationId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing the live event PollChanged for a closed poll failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogAnnounceFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId);
}
