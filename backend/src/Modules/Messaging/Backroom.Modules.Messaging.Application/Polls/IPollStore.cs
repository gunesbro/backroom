namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>Polls in the current unit of work, which row-level security limits to the entered organization (docs/contracts/phase-2.md, "Server details (step 19, polls)").</summary>
internal interface IPollStore
{
    /// <summary>Stores the poll and its options (ids 1 to n in order) in one statement. The message row exists already.</summary>
    Task AddAsync(NewPoll poll, CancellationToken cancellationToken);

    /// <summary>
    /// The poll with its options and the account's own choice, in one statement; <see langword="null"/> if there is no such poll or its message is deleted.
    /// With <paramref name="forUpdate"/> the poll row is locked until the end of the transaction: every write to a poll takes it first, then the conversation's
    /// row, and so does the delete of a poll message and the closing job (one order, so they cannot deadlock).
    /// </summary>
    Task<PollRecord?> FindAsync(Guid messageId, Guid accountId, bool forUpdate, CancellationToken cancellationToken);

    /// <summary>Locks the poll row of a message (if it has one) until the end of the transaction; used before a poll message is deleted.</summary>
    Task LockAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>
    /// Makes the account's choice exactly <paramref name="optionIds"/> (the votes no longer chosen go, the new ones come) and moves the option counts and the voter
    /// count by the difference, in two statements under the poll row lock. <see langword="false"/> when nothing changed (the same choice again).
    /// </summary>
    Task<bool> ReplaceVotesAsync(Guid organizationId, Guid messageId, Guid accountId, IReadOnlyList<int> optionIds, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Removes the account's votes and the counts they made; <see langword="false"/> if there were none.</summary>
    Task<bool> RemoveVotesAsync(Guid messageId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Closes an open poll at <paramref name="closedAt"/> and, when it is anonymous, deletes every vote row in the same statement (the counts stay);
    /// <see langword="false"/> if it was closed already.
    /// </summary>
    Task<bool> CloseAsync(Guid messageId, DateTimeOffset closedAt, CancellationToken cancellationToken);

    /// <summary>The voters of an option, newest vote first, by <c>(created_at, account_id)</c> strictly before the keyset position, at most <paramref name="count"/>: one statement on <c>poll_votes_option_idx</c>.</summary>
    Task<IReadOnlyList<PollVoter>> ListVotersAsync(Guid messageId, int optionId, DateTimeOffset beforeAt, Guid beforeId, int count, CancellationToken cancellationToken);
}
