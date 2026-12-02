namespace Backroom.Modules.Messaging.Presentation;

/// <summary>A root message's thread (docs/contracts/phase-2.md, flow 1 "Threads"): its id (a conversation id), the reply count and the latest reply's time and whether the reader follows it now (the reader's own state).</summary>
public sealed record ThreadSummaryResponse(Guid ThreadId, int ReplyCount, DateTimeOffset? LastReplyAt, bool Following);

/// <summary>What a <c>thread_broadcast</c> row ("also send to channel") shows: the reply, its thread and the thread's root message.</summary>
public sealed record BroadcastOfResponse(Guid MessageId, Guid ThreadId, Guid RootMessageId);
