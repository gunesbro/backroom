namespace Backroom.Modules.Messaging.Presentation;

/// <summary>The other people of a DM (one) or group DM (two to eight); the caller is never named.</summary>
public sealed record CreateDirectMessageRequest(IReadOnlyList<Guid>? AccountIds = null);
