using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// What a forwarded copy shows of its original (docs/contracts/phase-2.md, "Server details (step 16)"), for the person reading. A deleted original
/// answers <c>Deleted</c>, <c>Source</c> and nothing else (no content, author or time). The link (<c>OriginalMessageId</c>, <c>OriginalConversationId</c>,
/// and for a thread reply <c>ThreadId</c> and <c>RootMessageId</c>) is present only if the person can read the original now. An original the plan hides
/// answers <c>Hidden: true</c>, <c>Deleted: false</c>, <c>Source</c> and nothing else (Phase 2 step 20; the client shows the plan placeholder).
/// </summary>
public sealed record ForwardResponse(
    ForwardSourceResponse Source,
    bool Deleted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalMessageId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalConversationId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ThreadId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? RootMessageId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AuthorAccountId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull), JsonConverter(typeof(RawJsonConverter))] string? Blocks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CreatedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Hidden = null);

/// <summary>Where the original lives: <c>public_channel</c> (with its name), <c>private_channel</c> or <c>dm</c> (a DM or group DM), never a name or a participant of the last two.</summary>
public sealed record ForwardSourceResponse(string Kind, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null);

/// <summary>A forward request: 1 to 10 targets, each a conversation or the accounts of a DM or group DM, an optional note in blocks and the client's request id.</summary>
public sealed record ForwardMessageRequest(IReadOnlyList<ForwardTargetRequest?>? Targets, System.Text.Json.JsonElement? Note, Guid? ClientRequestId);

/// <summary>Exactly one of <c>ConversationId</c> and <c>AccountIds</c>.</summary>
public sealed record ForwardTargetRequest(Guid? ConversationId = null, IReadOnlyList<Guid>? AccountIds = null);

/// <summary>The answer to a forward: one copy per target (the same conversation named twice is one), in the order the targets were named.</summary>
public sealed record ForwardedCopiesResponse(IReadOnlyList<ForwardedCopyResponse> Copies);

public sealed record ForwardedCopyResponse(Guid ConversationId, Guid MessageId, long Seq, string Epoch);
