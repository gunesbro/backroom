namespace Backroom.Modules.Messaging.Application.History;

/// <summary>
/// What one probe of a conversation found for a visible-from moment: the boundary's number, the creation time of the earliest message the probe saw at
/// or after the moment (<see langword="null"/> when every message is hidden), and whether any message lies below the boundary.
/// </summary>
internal sealed record BoundaryProbe(long VisibleFromSeq, DateTimeOffset? FirstVisibleAt, bool HiddenExist);
