using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A conversation in the caller's list; <paramref name="Name"/> is <see langword="null"/> for kinds without one. <paramref name="ReadState"/>
/// (the caller's read state and unread count) is present only with <c>Features:ReadState</c>. <paramref name="ParticipantAccountIds"/> (the other
/// open members of a DM or group DM, at most 8) is present only for those kinds and with <c>Features:DirectMessages</c>. <paramref name="Prefs"/> (the
/// caller's own prefs) is present only with <c>Features:SidebarPrefs</c>, and so are <paramref name="LastMessageAt"/> and
/// <paramref name="Preview"/> (the newest live message), each only when the conversation has a message (a missing member means null). <paramref name="NoVisibleMessages"/> is <see langword="true"/> (present only
/// then, also with <c>Features:SidebarPrefs</c>) when the conversation has messages but the plan hides all of them, which tells it apart from one without messages.
/// </summary>
public sealed record ConversationResponse(
    Guid Id,
    string Kind,
    string? Name,
    DateTimeOffset CreatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConversationReadStateResponse? ReadState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ParticipantAccountIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrefsResponse? Prefs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? LastMessageAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConversationPreviewResponse? Preview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? NoVisibleMessages = null);

/// <summary>The newest live message of a conversation in the list: its id, its author and at most 120 characters of its plain text.</summary>
public sealed record ConversationPreviewResponse(Guid MessageId, Guid AuthorAccountId, string Text);
