namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// <c>PUT .../conversations/{id}/read-state { epoch, lastReadSeq, version, mode }</c>: <c>mode</c> is <c>auto</c> (needs the version last
/// seen) or <c>explicit</c> (mark read or unread; the version is not needed).
/// </summary>
public sealed record SetReadStateRequest(string? Epoch, long? LastReadSeq, long? Version, string? Mode);
