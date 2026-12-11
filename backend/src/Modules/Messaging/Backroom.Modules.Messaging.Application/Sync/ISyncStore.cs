namespace Backroom.Modules.Messaging.Application.Sync;

/// <summary>
/// The reads of sync (docs/contracts/phase-2.md, "Server details (step 14)"), in the entered organization (row-level security); every
/// statement names the account it reads for, never one taken from a request. Every list is bounded by its caller and keyset-paged.
/// </summary>
internal interface ISyncStore
{
    /// <summary>The account's feed position (<c>activity_cursors</c> and the lowest stored <c>activity</c> number).</summary>
    Task<FeedPosition> GetFeedPositionAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>The account's feed rows with a number above <paramref name="afterSeq"/>, ascending, at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<SyncActivity>> ListActivityAsync(Guid organizationId, Guid accountId, long afterSeq, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);

    /// <summary>The conversations among <paramref name="conversationIds"/> the account is an open member of.</summary>
    Task<IReadOnlySet<Guid>> OpenMembershipsAmongAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken);

    /// <summary>The conversations of the account's open memberships (threads aside, archived ones included) with an id above <paramref name="afterId"/>, by id. With <paramref name="visibleFrom"/> (the plan's visible-from moment, <see langword="null"/> when nothing is hidden) each carries its boundary and its unread count starts there.</summary>
    Task<IReadOnlyList<SyncConversation>> ListConversationsAsync(
        Guid organizationId, Guid accountId, Guid afterId, int count, bool withReadState, bool withParticipants, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);

    /// <summary>The account's open mentions (see <see cref="OpenMention"/>), newest first, looking at its newest <paramref name="scanLimit"/> mentions. Mentions in messages the plan hides are left out.</summary>
    Task<IReadOnlyList<OpenMention>> ListOpenMentionsAsync(
        Guid organizationId, Guid accountId, int scanLimit, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);

    /// <summary>Whether the organization has a recent (<c>pending</c>) or a stuck (<c>degraded</c>) <c>feed_pending</c> row, judged at <paramref name="now"/>.</summary>
    Task<SyncFlags> GetFlagsAsync(Guid organizationId, DateTimeOffset now, CancellationToken cancellationToken);
}
