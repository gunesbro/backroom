namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>A message as the preview read sees it; <see cref="Text"/> is null for a deleted message or one without text.</summary>
internal sealed record MessagePreviewSource(Guid Id, Guid ConversationId, string? Text, long Seq);
