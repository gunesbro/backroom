namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// The flag <c>Features:ActivityFeed</c> (docs/contracts/phase-2.md, "Server details (step 13)"). Off (the default outside development): no
/// <c>feed_pending</c> row and no feed row is written, the feed writer's consumers are not registered, and a quoted reply notifies its
/// author directly in the send transaction as before. On: the changes record <c>feed_pending</c>, the feed writer writes the rows and
/// announces them (<c>messaging.activity-added.v1</c> and the live <c>ActivityAdded</c>), and the send path no longer writes the direct
/// quoted-reply event, so nobody is notified twice. Stored rows stay when it is turned off.
/// </summary>
internal sealed record ActivityFeed(bool Enabled)
{
    public const string Flag = "Features:ActivityFeed";

    /// <summary>How long a feed row is kept (docs/adr/0011); a sync cursor older than this needs a full resync.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
}
