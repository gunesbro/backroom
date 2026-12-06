namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A new poll (docs/contracts/phase-2.md, "HTTP APIs" and "Server details (step 19, polls)"): <c>Multiple</c> and <c>Anonymous</c> default to <c>false</c>,
/// <c>ResultsVisibility</c> (<c>always</c>, <c>after_voting</c>, <c>after_closing</c>) to <c>after_voting</c>; <c>ClosesAt</c> is an ISO 8601 time with a zone, 5 minutes to 90 days ahead,
/// and absent means the poll closes 30 days after it is created.
/// </summary>
public sealed record CreatePollRequest(
    Guid? ClientMessageId, string? Question, IReadOnlyList<string?>? Options, bool? Multiple, bool? Anonymous, string? ResultsVisibility, string? ClosesAt);

/// <summary>A vote: the ids of the options chosen (the poll's own option ids), exactly one unless the poll allows several.</summary>
public sealed record PollVoteRequest(IReadOnlyList<int>? OptionIds);
