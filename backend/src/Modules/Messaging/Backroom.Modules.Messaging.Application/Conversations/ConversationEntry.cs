using Backroom.Modules.Messaging.Application.ReadStates;

namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// A conversation in a person's list. <paramref name="Name"/> is <see langword="null"/> for kinds that have none.
/// <paramref name="SortAt"/> is the time of the newest message, or the creation time when there is none.
/// <paramref name="ReadState"/> is the person's read state and unread count, present only with <c>Features:ReadState</c>.
/// <paramref name="ParticipantAccountIds"/> are the other open members of a DM or group DM (at most 8, sorted), present only for those kinds and
/// with <c>Features:DirectMessages</c>.
/// </summary>
internal sealed record ConversationEntry(
    Guid Id, string Kind, string? Name, DateTimeOffset CreatedAt, DateTimeOffset SortAt, UnreadState? ReadState = null, IReadOnlyList<Guid>? ParticipantAccountIds = null);
