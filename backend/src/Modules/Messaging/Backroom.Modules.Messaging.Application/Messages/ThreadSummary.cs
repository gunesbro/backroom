namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>A root message's thread (Phase 2 step 12): the thread's conversation id, how many replies it has had, when the latest came and whether the reading account follows it now (their own state, never anyone else's).</summary>
internal sealed record ThreadSummary(Guid ThreadId, int ReplyCount, DateTimeOffset? LastReplyAt, bool Following = false);

/// <summary>What a <c>thread_broadcast</c> row refers to: the reply whose content it shows, and the reply's thread and that thread's root message.</summary>
internal sealed record BroadcastReference(Guid MessageId, Guid ThreadId, Guid RootMessageId);
