namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>A pinned message (never a tombstone) and when it was pinned, the sort key of the pin list.</summary>
internal sealed record PinnedMessage(MessageEntry Message, DateTimeOffset PinnedAt);
