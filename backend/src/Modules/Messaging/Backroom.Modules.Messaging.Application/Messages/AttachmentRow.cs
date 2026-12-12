namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>A file a message carries (<c>message_attachments</c>), in its place in the message.</summary>
internal sealed record AttachmentRow(Guid MessageId, Guid FileId);

/// <summary>
/// A message that carries a file, with one live copy of it per row (the copy columns are <see langword="null"/> when it has none): enough to ask whether
/// the reader may read the message, or a forwarded copy, and whether the plan hides it.
/// </summary>
internal sealed record FileCarrier(Guid MessageId, Guid ConversationId, long Seq, Guid? CopyId, Guid? CopyConversationId, long? CopySeq);
