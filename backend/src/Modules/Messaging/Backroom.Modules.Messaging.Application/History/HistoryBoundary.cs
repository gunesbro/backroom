namespace Backroom.Modules.Messaging.Application.History;

/// <summary>
/// The visibility boundary of one conversation (docs/contracts/phase-2.md, "Sequence numbers", "History boundary"): messages with a <c>seq</c> below
/// <paramref name="VisibleFromSeq"/> exist but are hidden. <paramref name="HiddenExist"/> tells whether any message lies below it, so a read that
/// ends at the boundary can say it stopped there rather than at the conversation's start.
/// </summary>
internal sealed record HistoryBoundary(DateTimeOffset VisibleFrom, long VisibleFromSeq, bool HiddenExist)
{
    /// <summary>The only reason in Phase 2.</summary>
    public const string PlanReason = "plan";

    /// <summary>Whether the message with this number is hidden.</summary>
    public bool Hides(long seq) => seq < VisibleFromSeq;
}
