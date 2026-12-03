using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A DM or group DM <c>POST .../dms</c> opened (<c>201</c> new, <c>200</c> existing), in the shape of an item of the caller's list:
/// <paramref name="ParticipantAccountIds"/> are the other open members (at most 8, sorted); <paramref name="ReadState"/> and the
/// <paramref name="Epoch"/> its numbers belong to are present only with <c>Features:ReadState</c>. Names are never part of it.
/// </summary>
public sealed record DirectMessageResponse(
    Guid Id,
    string Kind,
    string? Name,
    DateTimeOffset CreatedAt,
    IReadOnlyList<Guid> ParticipantAccountIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConversationReadStateResponse? ReadState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Epoch = null);
