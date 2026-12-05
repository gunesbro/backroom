namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// Scheduled messages in the current unit of work, under row-level security; every statement names the organization and, for the author's own
/// operations, the account (docs/contracts/phase-2.md, "Server details (step 18)"). The dispatch job, which has no content access, is not part of this
/// interface: it works through the maintenance role (<c>ScheduledDispatchJob</c>).
/// </summary>
internal interface IScheduledStore
{
    /// <summary>Takes the person's transaction-level advisory lock, so the limit of pending drafts is counted without a race.</summary>
    Task LockPersonAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Inserts the row if the person has fewer than <paramref name="pendingLimit"/> pending drafts and fewer than <paramref name="totalLimit"/> drafts in all (counted in the statement; the caller holds the person's lock);
    /// <see langword="false"/> when the limit is reached.
    /// </summary>
    Task<bool> AddAsync(NewScheduledMessage row, int pendingLimit, int totalLimit, CancellationToken cancellationToken);

    /// <summary>The author's drafts by <c>(send_at, id)</c> ascending strictly after the position, at most <paramref name="count"/>: one statement on the author's index.</summary>
    Task<IReadOnlyList<ScheduledEntry>> ListAsync(Guid organizationId, Guid accountId, DateTimeOffset afterSendAt, Guid afterId, int count, CancellationToken cancellationToken);

    /// <summary>The author's draft, or <see langword="null"/> (unknown, of someone else: the same). With <paramref name="forUpdate"/> the row is locked until the unit of work ends.</summary>
    Task<ScheduledEntry?> GetAsync(Guid organizationId, Guid accountId, Guid id, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>The draft of any author, locked until the unit of work ends: for the consumer, which acts as the author. Never reachable from a request.</summary>
    Task<ScheduledEntry?> LockForDispatchAsync(Guid organizationId, Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Changes the author's draft. A new time (or any change of a failed draft's time) makes it <c>pending</c> again and clears the failure, the claim and the attempts.
    /// Returns the row after the change, <see langword="null"/> when there is none. The caller holds the row's lock.
    /// </summary>
    Task<ScheduledEntry?> UpdateAsync(Guid organizationId, Guid accountId, Guid id, ScheduledPatch patch, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>How many pending drafts the person has, counted up to <paramref name="limit"/> (the caller holds the person's lock).</summary>
    Task<int> CountPendingAsync(Guid organizationId, Guid accountId, int limit, CancellationToken cancellationToken);

    /// <summary>Deletes the draft (sent, or removed by its author); <see langword="false"/> if there was none.</summary>
    Task<bool> DeleteAsync(Guid organizationId, Guid id, CancellationToken cancellationToken);

    /// <summary>Deletes the author's draft; <see langword="false"/> if there was none (unknown or someone else's).</summary>
    Task<bool> DeleteOwnAsync(Guid organizationId, Guid accountId, Guid id, CancellationToken cancellationToken);

    /// <summary>Deletes every draft of the person in the organization (they are no longer a member); at most <c>MaxDrafts</c> rows.</summary>
    Task DeleteAllOfAccountAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>Marks the draft <c>failed</c> with the reason code and the time (the retention clock), and clears the claim.</summary>
    Task MarkFailedAsync(Guid organizationId, Guid id, string failureCode, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Gives a claimed draft back (its time was moved while the event was on its way): the claim and the attempts are cleared.</summary>
    Task ReleaseClaimAsync(Guid organizationId, Guid id, CancellationToken cancellationToken);

    /// <summary>A savepoint in the unit of work, so a refused send can be undone without losing the unit of work.</summary>
    Task SaveAsync(string name, CancellationToken cancellationToken);

    /// <summary>Undoes everything since <see cref="SaveAsync"/>.</summary>
    Task RollbackToAsync(string name, CancellationToken cancellationToken);
}
