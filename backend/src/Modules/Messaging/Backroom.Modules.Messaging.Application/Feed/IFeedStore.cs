namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// <c>messaging.activity</c>, <c>activity_cursors</c>, <c>feed_pending</c> and the reads the feed writer needs, in the entered
/// organization (row-level security). Ids only, never content. Every list is bounded by its caller.
/// </summary>
internal interface IFeedStore
{
    /// <summary>Records that an event that will produce feed rows was committed; the writer removes it with the rows.</summary>
    Task AddPendingAsync(Guid organizationId, Guid eventId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Removes the event's pending row (in the transaction that writes its rows, or finds there is nothing to write). Returns how many rows it removed: zero means the event was not recorded as pending.</summary>
    Task<int> CompletePendingAsync(Guid organizationId, Guid eventId, CancellationToken cancellationToken);

    /// <summary>The accounts the message mentions (at most 50 by the send rules).</summary>
    Task<IReadOnlyList<Guid>> MentionedAccountsAsync(Guid organizationId, Guid messageId, CancellationToken cancellationToken);

    /// <summary>The followers of the thread that did not unfollow, by account id, after <paramref name="afterAccountId"/> (keyset).</summary>
    Task<IReadOnlyList<Guid>> FollowersAsync(Guid organizationId, Guid threadId, Guid? afterAccountId, int limit, CancellationToken cancellationToken);

    /// <summary>The open members of the conversation (a DM or group DM; at most <paramref name="limit"/>).</summary>
    Task<IReadOnlyList<Guid>> OpenMembersAsync(Guid organizationId, Guid conversationId, int limit, CancellationToken cancellationToken);

    /// <summary>The kind of the conversation, or <see langword="null"/> if it does not exist.</summary>
    Task<string?> ConversationKindAsync(Guid organizationId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>The author and the readable conversation (a thread's parent) of a message, or <see langword="null"/> if it does not exist.</summary>
    Task<EditedMessageInfo?> FindMessageAsync(Guid organizationId, Guid messageId, CancellationToken cancellationToken);

    /// <summary>The accounts among <paramref name="accountIds"/> that already have a feed row for the message.</summary>
    Task<IReadOnlySet<Guid>> AccountsWithRowForMessageAsync(
        Guid organizationId, Guid messageId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);

    /// <summary>
    /// Writes one row per entry (one account once) in one statement: each account's cursor row is locked in account order
    /// and advanced, so the numbers follow commit order, and the row takes the number.
    /// </summary>
    Task<IReadOnlyList<WrittenFeedRow>> WriteAsync(
        Guid organizationId, IReadOnlyList<FeedEntry> entries, Guid? conversationId, Guid? messageId, Guid actorAccountId, DateTimeOffset at,
        CancellationToken cancellationToken);

    /// <summary>Applies a setting if its version is newer than the stored one; returns whether it changed the projection.</summary>
    Task<bool> ApplyMentionSettingAsync(
        Guid organizationId, Guid accountId, Guid? conversationId, bool ignoreGroupMentions, long version, CancellationToken cancellationToken);
}
