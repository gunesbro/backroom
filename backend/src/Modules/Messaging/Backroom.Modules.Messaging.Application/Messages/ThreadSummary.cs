namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>A root message's thread (Phase 2 step 12): the thread's conversation id, how many replies it has had and when the latest came.</summary>
internal sealed record ThreadSummary(Guid ThreadId, int ReplyCount, DateTimeOffset? LastReplyAt);

/// <summary>What a <c>thread_broadcast</c> row refers to: the reply whose content it shows, and the reply's thread.</summary>
internal sealed record BroadcastReference(Guid MessageId, Guid ThreadId);
