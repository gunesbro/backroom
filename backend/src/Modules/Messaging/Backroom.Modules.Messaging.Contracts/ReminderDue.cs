using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// A saved message's reminder is due (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"). Written by Messaging's own
/// maintenance job when it claims the due row and consumed by Messaging's feed writer, which checks read access again and writes the
/// <c>reminder_due</c> row. Ids only, never text.
/// </summary>
public sealed record ReminderDue(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid AccountId,
    Guid MessageId) : IIntegrationEvent
{
    public static string EventType => "messaging.reminder-due.v1";
}
