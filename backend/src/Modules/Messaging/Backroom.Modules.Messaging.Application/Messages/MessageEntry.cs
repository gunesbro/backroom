using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Saved;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// A stored message. <paramref name="Seq"/> is its place in the conversation, in commit order, and
/// <paramref name="VersionSeq"/> the number of its latest change (docs/adr/0011). <paramref name="Blocks"/> is the
/// stored JSON of its blocks (validated when it was written). A deleted message is a tombstone:
/// <paramref name="DeletedAt"/> is set and <paramref name="Text"/>, <paramref name="Blocks"/> and <paramref name="EditedAt"/> are <see langword="null"/>.
/// <paramref name="EditedAt"/> is the time of the latest edit, <see langword="null"/> for a message never edited.
/// <paramref name="ReplyTo"/> is the quote of a reply (<see langword="null"/> for other messages and for tombstones).
/// <paramref name="Reactions"/> is the reaction summary (<see langword="null"/> when the reactions flag is off and for tombstones, empty when nobody reacted).
/// <paramref name="Kind"/> is the message kind (<see langword="null"/> when the threads flag is off, so reads keep their earlier shape); <paramref name="Thread"/> the thread summary of a root (kept on its tombstone: deleting a root keeps its thread); <paramref name="BroadcastOf"/> what a <c>thread_broadcast</c> row shows (its content, reactions and pin are the reply's). Phase 2 step 12.
/// <paramref name="ForwardOfMessageId"/> is the original of a forwarded copy (Phase 2 step 16), <paramref name="NoteBlocks"/> its note as stored and <paramref name="Forward"/> what it shows of the original for the reader (filled with the page; see <see cref="ForwardView"/>). A copy stores no content of the original: its <paramref name="Text"/> is the note's (empty without one) and its <paramref name="Blocks"/> are empty.
/// <paramref name="Pinned"/> is who pinned the message and when (<see langword="null"/> when the pins flag is off; otherwise a state whose pin is null for an unpinned message and a tombstone).
/// <paramref name="Saved"/> is the reader's own saved state (Phase 2 step 18): <see langword="null"/> when the message is not saved by the reader, when the saved flag is off and on tombstones.
/// <paramref name="Attachments"/> are the files the message carries, in order (Phase 2 step 22): <see langword="null"/> when the attachments flag is off and on tombstones, empty when it carries none; a forwarded copy shows its original's (none when the original is deleted or hidden), a <c>thread_broadcast</c> row its reply's.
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
    PinState? Pinned = null,
    string? Kind = MessageKinds.Text,
    ThreadSummary? Thread = null,
    BroadcastReference? BroadcastOf = null,
    Guid? ForwardOfMessageId = null,
    string? NoteBlocks = null,
    ForwardView? Forward = null,
    SavedState? Saved = null,
    IReadOnlyList<FileAttachment>? Attachments = null)
{
    /// <summary>The message whose reactions and pin this one shows: the reply for a <c>thread_broadcast</c> row, else itself.</summary>
    public Guid ContentId => BroadcastOf?.MessageId ?? Id;
}
