namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// The flag <c>Features:ScheduledMessages</c> (docs/contracts/phase-2.md, "Server details (step 18, scheduled messages and off-hours)"). Off (the default outside
/// development until the gate passes): the scheduled-message endpoints answer <c>404 messaging.scheduled_messages_unavailable</c> before anything else is
/// looked at, and the worker does not register the dispatch job and its consumer, so nothing is sent; stored rows stay (the retention job of failed drafts
/// runs regardless, because it erases content). The off-hours route is behind <c>Features:DirectMessages</c> instead.
/// </summary>
internal sealed record ScheduledMessagesFeature(bool Enabled)
{
    public const string Flag = "Features:ScheduledMessages";

    /// <summary>Pending drafts a person may have.</summary>
    public const int MaxPending = 100;

    /// <summary>All drafts a person may have, pending and failed together (failed ones stay 7 days), so a person cannot pile up content.</summary>
    public const int MaxDrafts = 200;

    /// <summary>The earliest time a message may be scheduled for, after now.</summary>
    public static readonly TimeSpan MinLead = TimeSpan.FromMinutes(1);

    /// <summary>The latest time a message may be scheduled for, after now.</summary>
    public static readonly TimeSpan MaxLead = TimeSpan.FromDays(120);

    /// <summary>How long a failed draft is kept (its content with it) before the retention job deletes it.</summary>
    public static readonly TimeSpan FailedRetention = TimeSpan.FromDays(7);
}
