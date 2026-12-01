using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A followed thread (docs/contracts/phase-2.md, "HTTP APIs": <c>GET /threads</c>): the thread, the conversation its root is in, the root, the
/// reply count, the latest reply's time and the caller's read state in the thread (unread capped at 100). The numbers belong to the page's
/// <c>Epoch</c>.
/// </summary>
public sealed record FollowedThreadResponse(
    Guid ThreadId, Guid ConversationId, Guid RootMessageId, int ReplyCount, DateTimeOffset LastReplyAt, ConversationReadStateResponse ReadState);

/// <summary>A page of followed threads, newest reply first.</summary>
public sealed record FollowedThreadsResponse(
    IReadOnlyList<FollowedThreadResponse> Items,
    string? Next,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Epoch = null);
