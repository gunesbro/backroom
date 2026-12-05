namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>The states a stored scheduled message has; a message that was sent, or deleted by its author, leaves no row.</summary>
internal static class ScheduledStatus
{
    public const string Pending = "pending";
    public const string Failed = "failed";
}
