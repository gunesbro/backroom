using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Messaging.Contracts;

/// <summary>
/// A poll changed: a vote was cast, changed or withdrawn, or the poll was closed (docs/contracts/phase-2.md, "Server details (step 19, polls)"). Ids and
/// numbers only, never a count, a question, an option or a voter: what a reader may see of a poll depends on the reader.
/// </summary>
public sealed record PollChanged(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid ConversationId,
    Guid MessageId,
    long VersionSeq,
    long ChangeSeq) : IIntegrationEvent
{
    public static string EventType => "messaging.poll-changed.v1";
}
