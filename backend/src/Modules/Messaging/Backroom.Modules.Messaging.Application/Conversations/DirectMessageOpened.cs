namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// The DM or group DM <c>POST .../dms</c> opened, as the caller's list shows it. <paramref name="Created"/> is <see langword="false"/> for one that
/// existed. <paramref name="Epoch"/> belongs to the entry's read state (<c>Features:ReadState</c> only).
/// </summary>
internal sealed record DirectMessageOpened(ConversationEntry Entry, bool Created, string? Epoch);
