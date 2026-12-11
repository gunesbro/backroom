using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Realtime.Infrastructure.Gateway;

/// <summary>
/// Worker role, behind <c>Features:PlanLimits</c>: <c>organization.limits-changed.v1</c> → the live <c>HistoryBoundaryChanged</c> to the
/// organization's group (docs/contracts/phase-2.md, flow 12). <c>visibleFrom</c> is computed here from the event's days and
/// <see cref="TimeProvider"/> (<see langword="null"/> when unlimited); it is not stored anywhere. Sent after the commit, best effort: a client
/// that misses it learns the boundary on its next sync, which every read returns. A redelivery is skipped by the consumer's inbox.
/// </summary>
internal sealed partial class OrganizationLimitsChangedConsumer(
    ILiveEventPublisher live, AfterCommitActions afterCommit, TimeProvider timeProvider, ILogger<OrganizationLimitsChangedConsumer> logger)
    : IIntegrationEventHandler<OrganizationLimitsChangedEvent>
{
    public Task HandleAsync(OrganizationLimitsChangedEvent integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        if (!integrationEvent.HistoryChanged)
        {
            return Task.CompletedTask;
        }

        var visibleFrom = integrationEvent.VisibleHistoryDays is { } days ? timeProvider.GetUtcNow().AddDays(-days) : (DateTimeOffset?)null;
        var payload = new HistoryBoundaryChangedPayload(integrationEvent.OrgId, visibleFrom);
        afterCommit.Add(token => PublishAsync(payload, token));
        return Task.CompletedTask;
    }

    private async Task PublishAsync(HistoryBoundaryChangedPayload payload, CancellationToken cancellationToken)
    {
        try
        {
            await live.PublishAsync(payload, cancellationToken);
        }
#pragma warning disable CA1031 // Best effort: the change is committed, a client that misses the live event learns the boundary on its next sync.
        catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
        {
            LogAnnounceFailed(logger, exception.GetType().Name, payload.OrgId);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing the live event HistoryBoundaryChanged failed ({ExceptionType}) in organization {OrganizationId}.")]
    private static partial void LogAnnounceFailed(ILogger logger, string exceptionType, Guid organizationId);
}
