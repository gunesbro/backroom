using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A message in <c>MessagePosted.v2</c>. <paramref name="Seq"/> is its place in the conversation in commit order and
/// <paramref name="VersionSeq"/> the number of its latest change (equal for a new message). <paramref name="Blocks"/>
/// is the rich text in the block schema (docs/contracts/phase-2.md, "Block schema"), as lists and string-keyed maps of
/// plain values, the same shape as the JSON of the HTTP API; the publisher has validated it. <paramref name="Text"/> is
/// the plain text (never escaped; clients escape when they render).
/// </summary>
/// <param name="Forward">Set on a forwarded copy (Phase 2 step 16): what it shows of its original; <c>Blocks</c> are empty and <c>Text</c> is the note's.</param>
/// <param name="NoteBlocks">The blocks of a forwarded copy's note, if it has one.</param>
/// <param name="BroadcastOf">Set on a <c>thread_broadcast</c> row ("also send to channel", Phase 2 step 12): the reply it shows and its thread.</param>
[MessagePackObject]
public sealed record LiveMessageV2(
    [property: Key("id")] Guid Id,
    [property: Key("seq")] long Seq,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("kind")] string Kind,
    [property: Key("clientMessageId")] Guid ClientMessageId,
    [property: Key("authorAccountId")] Guid AuthorAccountId,
    [property: Key("blocks")] IReadOnlyList<object> Blocks,
    [property: Key("text")] string Text,
    [property: Key("createdAt")] DateTimeOffset CreatedAt,
    [property: Key("replyTo")] LiveQuote? ReplyTo = null,
    [property: Key("broadcastOf")] LiveBroadcast? BroadcastOf = null,
    [property: Key("forward")] LiveForward? Forward = null,
    [property: Key("noteBlocks")] IReadOnlyList<object>? NoteBlocks = null,
    [property: Key("attachments")] IReadOnlyList<LiveAttachment>? Attachments = null);
