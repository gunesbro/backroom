using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>A page of the caller's conversations; <paramref name="Epoch"/> comes with the read states (<c>Features:ReadState</c>) only.</summary>
public sealed record ConversationsResponse(
    IReadOnlyList<ConversationResponse> Items,
    string? Next,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Epoch = null);
