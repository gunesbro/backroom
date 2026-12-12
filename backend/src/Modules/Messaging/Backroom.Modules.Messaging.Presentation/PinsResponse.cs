using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The pinned messages of a conversation, newest pin first, in the shape of every message read. <c>Next</c> is the opaque <c>after</c> of the
/// following page (<c>null</c> at the end), and <c>Epoch</c> the cell epoch the numbers in the items belong to. <c>HistoryBoundary</c> is present when
/// the organization's plan hides older messages (pins of hidden messages are left out).
/// </summary>
public sealed record PinsResponse(
    IReadOnlyList<MessageResponse> Items,
    string? Next,
    string Epoch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HistoryBoundaryResponse? HistoryBoundary = null);
