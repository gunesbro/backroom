namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// The kinds of feed rows and notifications (docs/contracts/phase-2.md, flow 8, "Inputs"). The wire names predate the contract's
/// prose: the contract's <c>reply</c> is <see cref="QuotedReply"/> (<c>quoted_reply</c>) and its <c>conversation_added</c> is
/// <see cref="Added"/> (<c>added</c>); Notifications' stored rows and its consumer already use these, so they are kept.
/// </summary>
public static class ActivityKinds
{
    public const string Mention = "mention";
    public const string GroupMention = "group_mention";
    public const string QuotedReply = "quoted_reply";
    public const string ThreadReply = "thread_reply";
    public const string DirectMessage = "dm_message";
    public const string Added = "added";
    public const string ReminderDue = "reminder_due";
    public const string ScheduledFailed = "scheduled_failed";
    public const string InvitationAccepted = "invitation_accepted";

    /// <summary>
    /// The contract's <c>conversation_removed</c>: a feed row only, so clients drop the conversation's content from their cache. It
    /// is never announced in <see cref="Contracts.ActivityAdded"/> and never notifies, so <see cref="IsKnown"/> does not name it.
    /// </summary>
    public const string Removed = "removed";

    /// <summary>Whether the text is a kind of notification this version knows (the kinds <see cref="Contracts.ActivityAdded"/> carries).</summary>
    public static bool IsKnown(string? kind) => kind is Mention or GroupMention or QuotedReply or ThreadReply or DirectMessage
        or Added or ReminderDue or ScheduledFailed or InvitationAccepted;

    /// <summary>Whether the text is a kind a feed row may have (every notification kind and <see cref="Removed"/>).</summary>
    public static bool IsFeedKind(string? kind) => kind == Removed || IsKnown(kind);
}
