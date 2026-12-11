using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// What a forwarded copy shows of its original (docs/contracts/phase-2.md, "Server details (step 16)"): the original's current content, or
/// <paramref name="Deleted"/> and nothing else of it (or <paramref name="Hidden"/> when the plan hides the original, likewise without content); where it lives (<paramref name="SourceKind"/>, the name only of a public channel); and the
/// link to it (<paramref name="OriginalMessageId"/> and the conversation, for a thread reply also the thread and its root) only when the reader may
/// follow it. A private channel says only <c>private_channel</c>, a DM or group DM only <c>dm</c>, never a name or a participant.
/// </summary>
internal sealed record ForwardView(
    string SourceKind,
    string? SourceName,
    bool Deleted,
    Guid? OriginalMessageId = null,
    Guid? OriginalConversationId = null,
    Guid? ThreadId = null,
    Guid? RootMessageId = null,
    Guid? AuthorAccountId = null,
    string? Blocks = null,
    string? Text = null,
    DateTimeOffset? CreatedAt = null,
    bool Hidden = false)
{
    public const string DirectKind = "dm";

    /// <summary>The view for one reader: the link when they can read the original now.</summary>
    public static ForwardView For(ForwardOrigin? origin) => Build(origin, link: origin is { Readable: true });

    /// <summary>The view of a live event, the same for everyone: the link only when the source is a public channel.</summary>
    public static ForwardView ForLive(ForwardOrigin? origin) => Build(origin, link: origin is { SourceKind: ConversationKinds.PublicChannel });

    private static ForwardView Build(ForwardOrigin? origin, bool link)
    {
        // An original that is gone (the schema never deletes one) reads as deleted from the most private source.
        if (origin is null)
        {
            return new ForwardView(ConversationKinds.PrivateChannel, null, Deleted: true);
        }

        var kind = origin.SourceKind switch
        {
            ConversationKinds.PublicChannel => ConversationKinds.PublicChannel,
            ConversationKinds.PrivateChannel => ConversationKinds.PrivateChannel,
            _ => DirectKind,
        };
        var name = kind == ConversationKinds.PublicChannel ? origin.SourceName : null;
        if (origin.Deleted)
        {
            return new ForwardView(kind, name, Deleted: true);
        }

        // An original the plan hides (docs/contracts/phase-2.md, flow 12): the copy shows the placeholder, never the content, the author or a link.
        if (origin.Hidden)
        {
            return new ForwardView(kind, name, Deleted: false, Hidden: true);
        }

        return new ForwardView(
            kind,
            name,
            Deleted: false,
            link ? origin.Id : null,
            link ? origin.ParentConversationId ?? origin.ConversationId : null,
            link && origin.ParentConversationId is not null ? origin.ConversationId : null,
            link ? origin.RootMessageId : null,
            origin.AuthorAccountId,
            origin.Blocks,
            origin.Text,
            origin.CreatedAt);
    }
}
