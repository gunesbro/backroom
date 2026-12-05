using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A conversation in the caller's list; <paramref name="Name"/> is <see langword="null"/> for kinds without one. <paramref name="ReadState"/>
/// (the caller's read state and unread count) is present only with <c>Features:ReadState</c>. <paramref name="ParticipantAccountIds"/> (the other
/// open members of a DM or group DM, at most 8) is present only for those kinds and with <c>Features:DirectMessages</c>. <paramref name="Prefs"/> (the
/// caller's own prefs) is present only with <c>Features:SidebarPrefs</c>.
/// </summary>
public sealed record ConversationResponse(
    Guid Id,
    string Kind,
    string? Name,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConversationReadStateResponse? ReadState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ParticipantAccountIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrefsResponse? Prefs = null);
