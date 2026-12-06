using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// An option of a poll. <c>VoteCount</c> is left out while the results are not shown to the reader.
/// </summary>
public sealed record PollOptionResponse(
    int OptionId,
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? VoteCount);

/// <summary>
/// A poll as the reader sees it (docs/contracts/phase-2.md, "Server details (step 19, polls)"). <c>ClosesAt</c> is the end (the one asked for, else 30 days after creation);
/// <c>Closed</c> is true once the poll was closed or its end has passed. <c>ResultsVisible</c> tells whether the counts (<c>VoterCount</c>, each <c>VoteCount</c>) are shown to this reader.
/// <c>MyOptionIds</c> is the reader's own choice and nobody else's (empty for a reader who did not vote, and for an anonymous poll once it is closed).
/// </summary>
public sealed record PollResponse(
    Guid MessageId,
    Guid ConversationId,
    long VersionSeq,
    string Question,
    bool Multiple,
    bool Anonymous,
    string ResultsVisibility,
    DateTimeOffset CreatedAt,
    DateTimeOffset ClosesAt,
    DateTimeOffset? ClosedAt,
    bool Closed,
    bool ResultsVisible,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? VoterCount,
    IReadOnlyList<PollOptionResponse> Options,
    IReadOnlyList<int> MyOptionIds,
    string Epoch);

/// <summary>The answer to creating a poll: the message (<c>Poll</c> is absent only when an idempotent repeat finds the message deleted) with its poll.</summary>
public sealed record SentPollResponse(
    SentMessageResponse Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PollResponse? Poll);

/// <summary>One voter of an option and when they voted.</summary>
public sealed record PollVoterResponse(Guid AccountId, DateTimeOffset VotedAt);

/// <summary>A page of voters, newest vote first; <c>Next</c> is the opaque <c>after</c> of the next page, <c>null</c> at the end.</summary>
public sealed record PollVotersResponse(IReadOnlyList<PollVoterResponse> Items, string? Next, string Epoch);
