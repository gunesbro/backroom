namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// A stored message. <paramref name="Seq"/> is its place in the conversation, in commit order, and
/// <paramref name="VersionSeq"/> the number of its latest change (docs/adr/0011). <paramref name="Blocks"/> is the
/// stored JSON of its blocks (validated when it was written). A deleted message is a tombstone:
/// <paramref name="DeletedAt"/> is set and <paramref name="Text"/>, <paramref name="Blocks"/> and <paramref name="EditedAt"/> are <see langword="null"/>.
/// <paramref name="EditedAt"/> is the time of the latest edit, <see langword="null"/> for a message never edited.
/// <paramref name="ReplyTo"/> is the quote of a reply (<see langword="null"/> for other messages and for tombstones).
/// <paramref name="Reactions"/> is the reaction summary (<see langword="null"/> when the reactions flag is off and for tombstones, empty when nobody reacted).
/// <paramref name="Pinned"/> is who pinned the message and when (<see langword="null"/> when the pins flag is off; otherwise a state whose pin is null for an unpinned message and a tombstone).
/// </summary>
internal sealed record MessageEntry(
    Guid Id,
    long Seq,
    long VersionSeq,
    Guid ClientMessageId,
    Guid AuthorAccountId,
    string? Text,
    string? Blocks,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeletedAt,
    DateTimeOffset? EditedAt = null,
    MessageQuote? ReplyTo = null,
    IReadOnlyList<ReactionSummary>? Reactions = null,
    PinState? Pinned = null);
