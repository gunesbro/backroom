using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A message was edited (docs/contracts/phase-2.md, "Live events"), sent to the conversation's group. It carries the new
/// content: <paramref name="Blocks"/> as lists and string-keyed maps of plain values (the shape of
/// <see cref="LiveMessageV2.Blocks"/>) and the plain <paramref name="Text"/>. <paramref name="VersionSeq"/> is the
/// message's new change number and <paramref name="ChangeSeq"/> the conversation's (the same number for an edit).
/// </summary>
/// <param name="EditedAt">The time of the edit, ISO 8601.</param>
/// <param name="Epoch">The cell epoch the numbers belong to.</param>
/// <param name="ThreadId">Set when the message is a reply in a thread (Phase 2 step 12): the thread's conversation id. <c>ConversationId</c> is then the
/// thread's parent (thread events go to the parent's group) and the numbers are the thread's own. Absent for every other message.</param>
/// <param name="Forward">Set for a forwarded copy whose original changed (Phase 2 step 16): the copy's new shape (<c>Blocks</c> empty, <c>Text</c> the note's).
/// A deleted original arrives this way too, with <c>Deleted</c> set; the copy itself is not deleted.</param>
/// <param name="Attachments">Set when the message's files changed (Phase 2 step 22: a file was deleted): the files it carries now; <c>EditedAt</c> is then the time of its last edit, empty for a message never edited.</param>
[MessagePackObject]
public sealed record MessageEditedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("messageId")] Guid MessageId,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("changeSeq")] long ChangeSeq,
    [property: Key("blocks")] IReadOnlyList<object> Blocks,
    [property: Key("text")] string Text,
    [property: Key("editedAt")] string EditedAt,
    [property: Key("epoch")] string Epoch,
    [property: Key("threadId")] Guid? ThreadId = null,
    [property: Key("forward")] LiveForward? Forward = null,
    [property: Key("attachments")] IReadOnlyList<LiveAttachment>? Attachments = null);
