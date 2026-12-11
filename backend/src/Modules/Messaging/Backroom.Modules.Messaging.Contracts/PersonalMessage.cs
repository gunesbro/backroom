namespace Backroom.Modules.Messaging.Contracts;

/// <summary>One of a person's own messages as the data-rights tools read it: its place, its times and its plain text and blocks (our JSON schema).</summary>
public sealed record PersonalMessage(Guid MessageId, Guid ConversationId, DateTimeOffset CreatedAt, DateTimeOffset? EditedAt, string Text, string? Blocks);
