using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// What a forwarded copy shows of its original in <c>MessagePosted.v2</c> and <c>MessageEdited</c> (docs/contracts/phase-2.md, "Server details (step 16)").
/// A live event is the same for every member of the group, so the link to the original (<paramref name="OriginalMessageId"/>,
/// <paramref name="OriginalConversationId"/>, <paramref name="ThreadId"/>, <paramref name="RootMessageId"/>) is present only when the source is a
/// public channel; clients read the message over HTTP to get the link a private source allows them. A deleted original carries
/// <paramref name="Deleted"/> and no content, author or time. <paramref name="Blocks"/> are lists and string-keyed maps of plain values, like
/// <see cref="LiveMessageV2.Blocks"/>.
/// </summary>
[MessagePackObject]
public sealed record LiveForward(
    [property: Key("source")] LiveForwardSource Source,
    [property: Key("deleted")] bool Deleted,
    [property: Key("originalMessageId")] Guid? OriginalMessageId = null,
    [property: Key("originalConversationId")] Guid? OriginalConversationId = null,
    [property: Key("threadId")] Guid? ThreadId = null,
    [property: Key("rootMessageId")] Guid? RootMessageId = null,
    [property: Key("authorAccountId")] Guid? AuthorAccountId = null,
    [property: Key("blocks")] IReadOnlyList<object>? Blocks = null,
    [property: Key("text")] string? Text = null,
    [property: Key("createdAt")] DateTimeOffset? CreatedAt = null,
    [property: Key("attachments")] IReadOnlyList<LiveAttachment>? Attachments = null);

/// <summary>
/// Where the original lives: <paramref name="Kind"/> is <c>public_channel</c>, <c>private_channel</c> or <c>dm</c> (a DM and a group DM); the
/// <paramref name="Name"/> only for a public channel.
/// </summary>
[MessagePackObject]
public sealed record LiveForwardSource(
    [property: Key("kind")] string Kind,
    [property: Key("name")] string? Name = null);
