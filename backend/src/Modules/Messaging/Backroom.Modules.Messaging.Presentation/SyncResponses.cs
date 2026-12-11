using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>A feed row (docs/contracts/phase-2.md, "Server details (step 14)"): ids and a kind only.</summary>
public sealed record SyncActivityResponse(
    long FeedSeq,
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ConversationId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? MessageId,
    Guid ActorAccountId,
    DateTimeOffset CreatedAt);

/// <summary>The person's read state in sync: the position, the version, the highest position their automatic reads reported and the unread count (capped at 100).</summary>
public sealed record SyncReadStateResponse(long LastReadSeq, long Version, long SeenSeq, int UnreadCount);

/// <summary>The compact state of a conversation the person is in (the delta's second phase); <c>HistoryBoundary</c> when the plan hides older messages.</summary>
public sealed record SyncConversationResponse(
    Guid ConversationId,
    string Kind,
    long ChangeSeq,
    long LastMessageSeq,
    bool Archived,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SyncReadStateResponse? ReadState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrefsResponse? Prefs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HistoryBoundaryResponse? HistoryBoundary = null);

/// <summary>A page of the delta; <paramref name="Cursor"/> is set on the last page only.</summary>
public sealed record SyncDeltaResponse(
    string Epoch,
    IReadOnlyList<SyncActivityResponse> Activity,
    IReadOnlyList<SyncConversationResponse> Conversations,
    string? Next,
    string? Cursor,
    bool Pending,
    bool Degraded,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SectionResponse>? Sections = null);

/// <summary>A conversation in the snapshot: the item of the conversation list plus its counters, the archive flag and, when the plan hides older messages, the boundary.</summary>
public sealed record SnapshotConversationResponse(
    Guid Id,
    string Kind,
    string? Name,
    DateTimeOffset CreatedAt,
    long ChangeSeq,
    long LastMessageSeq,
    bool Archived,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SyncReadStateResponse? ReadState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ParticipantAccountIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PrefsResponse? Prefs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HistoryBoundaryResponse? HistoryBoundary = null);

/// <summary>A mention of the person after their read position.</summary>
public sealed record OpenMentionResponse(Guid ConversationId, Guid MessageId, long Seq);

/// <summary>A page of the snapshot; the followed threads and open mentions come with the first page only.</summary>
public sealed record SyncSnapshotResponse(
    string Epoch,
    string Cursor,
    IReadOnlyList<SnapshotConversationResponse> Conversations,
    string? Next,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<FollowedThreadResponse>? FollowedThreads = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<OpenMentionResponse>? OpenMentions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SectionResponse>? Sections = null);
