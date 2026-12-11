using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// <c>Next</c> is the cursor of the following page (of the kind the request used), and <c>Epoch</c> the cell epoch every number in the page belongs to.
/// <c>HistoryBoundary</c> is present when the organization's plan hides older messages; <c>HistoryBoundaryReached</c> (only ever <see langword="true"/>)
/// when the page stopped at that boundary.
/// </summary>
public sealed record MessagesResponse(
    IReadOnlyList<MessageResponse> Items,
    long? Next,
    string Epoch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HistoryBoundaryResponse? HistoryBoundary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HistoryBoundaryReached = null);
