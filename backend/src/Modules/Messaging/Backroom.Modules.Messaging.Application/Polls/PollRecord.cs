namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>One option as stored, with whether the reading account chose it (<paramref name="Mine"/>: the reader's own row only).</summary>
internal sealed record PollOptionRecord(int OptionId, string Text, int VoteCount, bool Mine);

/// <summary>
/// A poll as stored, read for one account: the poll row, its message's conversation, author and version, and its options in order, with the account's own choice
/// (one statement). <paramref name="ClosesAt"/> and <paramref name="ClosedAt"/> are the stored values.
/// </summary>
internal sealed record PollRecord(
    Guid MessageId,
    Guid ConversationId,
    Guid AuthorAccountId,
    long VersionSeq,
    string Question,
    bool Multiple,
    bool Anonymous,
    string ResultsVisibility,
    int VoterCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ClosesAt,
    DateTimeOffset? ClosedAt,
    IReadOnlyList<PollOptionRecord> Options);

/// <summary>One voter of an option, with the time of the vote (non-anonymous polls only).</summary>
internal sealed record PollVoter(Guid AccountId, DateTimeOffset VotedAt);
