using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A message in a page. <c>VersionSeq</c> is the number of its latest change. <c>Blocks</c> is the rich text as a JSON
/// array in the block schema (docs/contracts/phase-2.md, "Block schema") and <c>Text</c> its plain form. A deleted
/// message is a tombstone: <c>DeletedAt</c> is set and <c>ClientMessageId</c>, <c>AuthorAccountId</c>, <c>Text</c> and
/// <c>Blocks</c> are null. Phase 2 step 12: <c>Kind</c> is <c>text</c> or <c>thread_broadcast</c> (absent on a tombstone); a root carries <c>Thread</c>
/// (also on its tombstone: deleting a root keeps its thread); a <c>thread_broadcast</c> row carries <c>BroadcastOf</c> and shows its reply's content.
/// </summary>
public sealed record MessageResponse(
    Guid Id,
    long Seq,
    long VersionSeq,
    Guid? ClientMessageId,
    Guid? AuthorAccountId,
    string? Text,
    [property: JsonConverter(typeof(RawJsonConverter))] string? Blocks,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DeletedAt,
    DateTimeOffset? EditedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MessageQuoteResponse? ReplyTo = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ReactionResponse>? Reactions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PinResponse? Pinned = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ThreadSummaryResponse? Thread = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BroadcastOfResponse? BroadcastOf = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ForwardResponse? Forward = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(RawJsonConverter))] string? NoteBlocks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SavedResponse? Saved = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<AttachmentResponse>? Attachments = null);
