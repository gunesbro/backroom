using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Notifications.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>notifications.settings-changed.v1</c> → the <c>mention_settings</c> projection (docs/contracts/phase-2.md, flow 3). A newer version
/// replaces the stored value; an equal or older one (a redelivery, an event that overtook a newer one) changes nothing, so the projection
/// ends at the newest version whatever the arrival order.
/// </summary>
internal sealed partial class MentionSettingsHandler(IFeedStore store, ILogger<MentionSettingsHandler> logger)
    : IIntegrationEventHandler<SettingsChanged>
{
    public async Task HandleAsync(SettingsChanged integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        if (integrationEvent.Version <= 0)
        {
            LogInvalidVersion(logger, integrationEvent.EventId, integrationEvent.OrgId);
            return;
        }

        await store.ApplyMentionSettingAsync(
            integrationEvent.OrgId, integrationEvent.AccountId, integrationEvent.ConversationId, integrationEvent.IgnoreGroupMentions,
            integrationEvent.Version, cancellationToken);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Event {EventId} of organization {OrganizationId} has a version that is not positive and was ignored.")]
    private static partial void LogInvalidVersion(ILogger logger, Guid eventId, Guid organizationId);
}
