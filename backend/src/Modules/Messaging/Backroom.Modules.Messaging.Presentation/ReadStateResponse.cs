namespace Backroom.Modules.Messaging.Presentation;

/// <summary>The caller's read state of the conversation after the request, with the cell epoch <c>lastReadSeq</c> belongs to.</summary>
public sealed record ReadStateResponse(long LastReadSeq, long Version, string Epoch);
