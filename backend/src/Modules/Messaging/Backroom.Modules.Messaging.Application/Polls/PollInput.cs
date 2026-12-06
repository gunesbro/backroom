namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>
/// A poll to create as the request carries it, before any rule is applied (docs/contracts/phase-2.md, "Server details (step 19, polls)").
/// <paramref name="ClosesAt"/> is an ISO 8601 time with a zone.
/// </summary>
internal sealed record PollInput(
    Guid? ClientMessageId,
    string? Question,
    IReadOnlyList<string?>? Options,
    bool? Multiple,
    bool? Anonymous,
    string? ResultsVisibility,
    string? ClosesAt);

/// <summary>The answer to creating a poll: the message and, unless it was deleted since (an idempotent repeat), the poll as the creator sees it.</summary>
internal sealed record SentPoll(Messages.SentMessage Sent, PollView? Poll);
