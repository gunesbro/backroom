namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>One page of a conversation's pins, newest pin first. <paramref name="Next"/> is the opaque <c>after</c> of the next page, <see langword="null"/> at the end.</summary>
internal sealed record PinPage(IReadOnlyList<MessageEntry> Messages, string? Next, string Epoch, History.HistoryBoundary? Boundary = null);
