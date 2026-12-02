using Backroom.Modules.Messaging.Application.ReadStates;

namespace Backroom.Modules.Messaging.Application.Threads;

/// <summary>
/// A followed thread the account can read (Phase 2 step 12): the thread, the conversation its root is in, the root, the root's reply count,
/// the time of the latest reply and the account's read state in the thread with its unread count (capped at 100).
/// </summary>
internal sealed record FollowedThread(
    Guid ThreadId, Guid ConversationId, Guid RootMessageId, int ReplyCount, DateTimeOffset LastReplyAt, UnreadState ReadState);

/// <summary>A page of followed threads, the cursor of the next page and the cell epoch the read states belong to.</summary>
internal sealed record FollowedThreadPage(IReadOnlyList<FollowedThread> Items, string? Next, string Epoch);
