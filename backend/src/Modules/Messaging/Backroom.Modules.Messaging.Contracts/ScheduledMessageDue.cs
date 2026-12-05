using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// A scheduled message is due (docs/contracts/phase-2.md, "Server details (step 18)"): the dispatch job, which runs as the maintenance role and reads no content,
/// claims due rows and writes this event into the outbox; Messaging's consumer sends the message as its author in the organization's context. Ids only.
/// Delivery is at least once: the consumer sends under a client message id derived from the scheduled row, so a repeat sends nothing twice.
/// </summary>
/// <paramref name="GaveUp"/> marks the one event of a row the job has given up on (its attempts ran out): the consumer only tells the author.
public sealed record ScheduledMessageDue(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid ScheduledId,
    bool GaveUp = false) : IIntegrationEvent
{
    public static string EventType => "messaging.scheduled-message-due.v1";
}
