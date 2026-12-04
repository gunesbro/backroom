namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// A forwarded copy: it stores no content of the original. <paramref name="Text"/> is the note's derived text and <paramref name="NoteBlocks"/> its
/// canonical JSON (both <see langword="null"/> without a note).
/// </summary>
internal sealed record NewForward(
    Guid Id,
    Guid OrgId,
    Guid ConversationId,
    long Seq,
    Guid AuthorAccountId,
    Guid ClientMessageId,
    string? Text,
    string? NoteBlocks,
    DateTimeOffset CreatedAt,
    Guid OriginalMessageId);

/// <summary>A live copy of an original (the worker refreshes it when the original changes): its conversation and the note's text.</summary>
internal sealed record ForwardedCopy(Guid Id, Guid ConversationId, string? NoteText);

/// <summary>A copy as the answer to a forward names it (also: an existing one found by its derived client message id, a retried forward).</summary>
internal sealed record ForwardedCopyRef(Guid ConversationId, Guid MessageId, long Seq);
