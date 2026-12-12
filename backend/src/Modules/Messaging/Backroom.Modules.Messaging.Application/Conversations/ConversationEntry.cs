using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Sidebar;

namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// A conversation in a person's list. <paramref name="Name"/> is <see langword="null"/> for kinds that have none.
/// <paramref name="SortAt"/> is the time of the newest message, or the creation time when there is none.
/// <paramref name="ReadState"/> is the person's read state and unread count, present only with <c>Features:ReadState</c>.
/// <paramref name="ParticipantAccountIds"/> are the other open members of a DM or group DM (at most 8, sorted), present only for those kinds and
/// with <c>Features:DirectMessages</c>. <paramref name="Prefs"/> are the caller's own prefs of the conversation, present only with <c>Features:SidebarPrefs</c>.
/// <paramref name="LastMessageAt"/> (the conversation's <c>last_message_at</c>) and <paramref name="Preview"/> (its newest live message) are read by the list with
/// <c>Features:SidebarPrefs</c> only; both stay <see langword="null"/> when the conversation has no message.
/// <paramref name="NoVisibleMessages"/> (also with <c>Features:SidebarPrefs</c>) is <see langword="true"/> when the conversation has messages but the plan hides all of them
/// (its newest message's seq is below the boundary; docs/contracts/phase-2.md, "Server details (step 20, history boundary)").
/// </summary>
internal sealed record ConversationEntry(
    Guid Id, string Kind, string? Name, DateTimeOffset CreatedAt, DateTimeOffset SortAt, UnreadState? ReadState = null, IReadOnlyList<Guid>? ParticipantAccountIds = null, ConversationPrefs? Prefs = null,
    DateTimeOffset? LastMessageAt = null, ConversationPreview? Preview = null, bool NoVisibleMessages = false);

/// <summary>The newest live message of a conversation as the list shows it: its id, its author (a broadcast row's reply's author) and its text cut to <see cref="MaxLength"/> characters.</summary>
internal sealed record ConversationPreview(Guid MessageId, Guid AuthorAccountId, string Text)
{
    /// <summary>The longest preview, in UTF-16 characters (docs/contracts/phase-2.md, "All DMs").</summary>
    public const int MaxLength = 120;
}
