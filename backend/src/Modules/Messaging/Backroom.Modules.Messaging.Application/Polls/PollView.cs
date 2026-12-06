namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>
/// A poll as one reader sees it (docs/contracts/phase-2.md, "Server details (step 19, polls)"). <paramref name="ResultsVisible"/> says whether the counts are
/// shown to this reader; when it is <see langword="false"/> every <see cref="PollOptionView.VoteCount"/> and <paramref name="VoterCount"/> is <see langword="null"/>.
/// <paramref name="MyOptionIds"/> is the reader's own choice and nobody else's. <paramref name="ClosesAt"/> is the effective end (the stored one, else the
/// creation time plus 30 days); <paramref name="Closed"/> is true once <paramref name="ClosedAt"/> is set or the end has passed.
/// </summary>
internal sealed record PollView(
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
    int? VoterCount,
    IReadOnlyList<PollOptionView> Options,
    IReadOnlyList<int> MyOptionIds,
    string Epoch);

internal sealed record PollOptionView(int OptionId, string Text, int? VoteCount);

/// <summary>A page of voters of one option, newest vote first; <paramref name="Next"/> is the opaque <c>after</c> of the next page.</summary>
internal sealed record PollVoterPage(IReadOnlyList<PollVoter> Voters, string? Next, string Epoch);
