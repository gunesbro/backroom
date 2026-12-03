namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// Records <c>feed_pending</c> in the transaction of a change that will produce feed rows (docs/adr/0011, "Pending events"), under the id
/// of the integration event the writer will consume. Does nothing while <see cref="ActivityFeed"/> is off.
/// </summary>
internal sealed class FeedPending(ActivityFeed feed, IFeedStore store)
{
    public bool Enabled => feed.Enabled;

    public async Task RecordAsync(Guid organizationId, Guid eventId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        if (feed.Enabled)
        {
            await store.AddPendingAsync(organizationId, eventId, at, cancellationToken);
        }
    }
}
