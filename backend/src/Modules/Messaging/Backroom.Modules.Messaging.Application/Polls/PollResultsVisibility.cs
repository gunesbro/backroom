namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>When a reader sees the counts of a poll (docs/contracts/phase-2.md, flow 4): as stored in <c>polls.results_visibility</c> and as sent in the request.</summary>
internal static class PollResultsVisibility
{
    public const string Always = "always";

    public const string AfterVoting = "after_voting";

    public const string AfterClosing = "after_closing";

    public static bool IsValid(string? value) => value is Always or AfterVoting or AfterClosing;
}
