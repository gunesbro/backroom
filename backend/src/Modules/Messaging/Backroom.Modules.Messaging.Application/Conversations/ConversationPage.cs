namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// One page of conversations by <c>(last message time DESC, id DESC)</c>; <paramref name="Next"/> is the opaque <c>after</c> of the following
/// page, if there is one. <paramref name="Epoch"/> is the cell epoch the read states' numbers belong to (with <c>Features:ReadState</c> only).
/// </summary>
internal sealed record ConversationPage(IReadOnlyList<ConversationEntry> Items, string? Next, string? Epoch = null);
