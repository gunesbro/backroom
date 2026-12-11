namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// An original as the forward shape of its copies needs it, with the one question that depends on the reader: <paramref name="Readable"/>, whether the
/// account asked about can read the original's conversation now. <paramref name="SourceKind"/> and <paramref name="SourceName"/> are the
/// conversation whose rule applies (a thread reply's parent); <paramref name="ParentConversationId"/> and <paramref name="RootMessageId"/> are set for a
/// thread reply, whose conversation is the thread. <paramref name="Hidden"/> is set when the plan hides the original (Phase 2 step 20).
/// </summary>
internal sealed record ForwardOrigin(
    Guid Id,
    Guid ConversationId,
    Guid AuthorAccountId,
    DateTimeOffset CreatedAt,
    bool Deleted,
    string? Text,
    string? Blocks,
    string SourceKind,
    string? SourceName,
    Guid? ParentConversationId,
    Guid? RootMessageId,
    bool Readable,
    bool Hidden = false);
