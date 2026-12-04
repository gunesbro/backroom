using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>
/// <c>messaging.message-edited.v1</c> in the worker: the feed writer's part (behind <c>Features:ActivityFeed</c>) and the refresh of the message's forwarded
/// copies (behind <c>Features:Forwarding</c>). One handler for both, because the queue of an event is one per consuming module and a second handler would
/// share it, each event reaching only one of them. One unit of work and one inbox row; a retry runs both parts again, which are idempotent.
/// </summary>
internal sealed class MessageEditedHandler(MessageEditedFeedHandler feed, ActivityFeed activityFeed, ForwardedCopyRefresher copies) : IIntegrationEventHandler<MessageEdited>
{
    public async Task HandleAsync(MessageEdited integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        if (activityFeed.Enabled)
        {
            await feed.HandleAsync(integrationEvent, cancellationToken);
        }

        await copies.RefreshAsync(integrationEvent.OrgId, integrationEvent.MessageId, cancellationToken);
    }
}

/// <summary><c>messaging.message-deleted.v1</c> → the copies of the deleted message show it as deleted (<see cref="ForwardedCopyRefresher"/>).</summary>
internal sealed class MessageDeletedHandler(ForwardedCopyRefresher copies) : IIntegrationEventHandler<MessageDeleted>
{
    public Task HandleAsync(MessageDeleted integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        return copies.RefreshAsync(integrationEvent.OrgId, integrationEvent.MessageId, cancellationToken);
    }
}
