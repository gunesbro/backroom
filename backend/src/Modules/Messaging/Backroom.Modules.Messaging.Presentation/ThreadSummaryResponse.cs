namespace Backroom.Modules.Messaging.Presentation;

/// <summary>A root message's thread (docs/contracts/phase-2.md, flow 1 "Threads"): its id (a conversation id), the reply count and the latest reply's time.</summary>
public sealed record ThreadSummaryResponse(Guid ThreadId, int ReplyCount, DateTimeOffset? LastReplyAt);

/// <summary>What a <c>thread_broadcast</c> row ("also send to channel") shows: the reply and its thread.</summary>
public sealed record BroadcastOfResponse(Guid MessageId, Guid ThreadId);
