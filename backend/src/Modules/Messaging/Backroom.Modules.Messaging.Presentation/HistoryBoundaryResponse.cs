namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The plan's history boundary of a conversation (docs/contracts/phase-2.md, "Sequence numbers", "History boundary"): messages with a <c>seq</c> below
/// <c>VisibleFromSeq</c> exist but are hidden; <c>Reason</c> is always <c>plan</c> in Phase 2.
/// </summary>
public sealed record HistoryBoundaryResponse(DateTimeOffset VisibleFrom, long VisibleFromSeq, string Reason);
