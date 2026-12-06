using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// A poll was closed by the closing job because its end had passed (docs/contracts/phase-2.md, flow 4 "Polls", "Server details (step 19, polls)"). Written
/// by Messaging's own maintenance job in the same transaction as the close and consumed by Messaging's worker, which publishes the live <c>PollChanged</c>
/// to the conversation. A close by the creator writes no event (the API publishes the live event itself). Ids and one number only: no counts, no voters, no text.
/// <paramref name="VersionSeq"/> is the message's new change number, which is also the conversation's.
/// </summary>
public sealed record PollClosed(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid ConversationId,
    Guid MessageId,
    long VersionSeq) : IIntegrationEvent
{
    public static string EventType => "messaging.poll-closed.v1";
}
