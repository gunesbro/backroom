namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The pinned messages of a conversation, newest pin first, in the shape of every message read. <c>Next</c> is the opaque <c>after</c> of the
/// following page (<c>null</c> at the end), and <c>Epoch</c> the cell epoch the numbers in the items belong to.
/// </summary>
public sealed record PinsResponse(IReadOnlyList<MessageResponse> Items, string? Next, string Epoch);
