namespace Backroom.Modules.Messaging.Application.Threads;

/// <summary><c>messaging.thread_followers</c> and the followed threads list, in the current unit of work (row-level security limits it to the entered organization).</summary>
internal interface IThreadStore
{
    /// <summary>
    /// Makes the accounts follow the thread in one statement: those without a row follow it; an explicit unfollow stays, except for
    /// <paramref name="replierAccountId"/>, whose reply makes them follow again. The accounts are distinct and sorted (lock order).
    /// </summary>
    Task AddFollowersAsync(Guid organizationId, Guid threadId, IReadOnlyList<Guid> accountIds, Guid replierAccountId, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Follows (<paramref name="following"/>) or unfollows the thread for the account; a row that already says so is left alone.</summary>
    Task SetFollowingAsync(Guid organizationId, Guid accountId, Guid threadId, bool following, DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>
    /// The threads the account follows and can read now (the parent's read rule, in the same statement), newest reply first by
    /// <c>(last reply time, thread id)</c> strictly after the keyset position, at most <paramref name="count"/>; with
    /// <paramref name="unreadOnly"/> only those with replies after the read position. Under a plan limit (<paramref name="visibleFrom"/>) a thread whose every
    /// reply is hidden is left out, unread counts start at the thread's boundary and the root's visibility is reported.
    /// </summary>
    Task<IReadOnlyList<FollowedThread>> ListFollowedAsync(
        Guid organizationId, Guid accountId, DateTimeOffset beforeAt, Guid beforeId, int count, bool unreadOnly, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);
}
