namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>A poll to store with its message: <paramref name="ClosesAt"/> is <see langword="null"/> without an end time (the closing job then closes it 30 days after <paramref name="CreatedAt"/>).</summary>
internal sealed record NewPoll(
    Guid OrgId,
    Guid MessageId,
    string Question,
    bool Multiple,
    bool Anonymous,
    string ResultsVisibility,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ClosesAt,
    IReadOnlyList<string> Options);
