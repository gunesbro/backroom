namespace Backroom.Modules.Messaging.Application.Saved;

/// <summary>
/// A person's saved messages in the current unit of work, which row-level security limits to the entered organization; every statement names the
/// account it works for, never one taken from a request (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)").
/// </summary>
internal interface ISavedStore
{
    /// <summary>
    /// Takes the person's saved-items lock (a statement of its own, so the statements after it read what the lock holders committed): the limit and the
    /// insert are one step for concurrent saves.
    /// </summary>
    Task LockAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Saves the message (a repeat keeps the row) and, with <paramref name="setReminder"/>, sets or clears (<paramref name="remindAt"/> null) its
    /// reminder, in one statement: the message must still be live, and a new row needs fewer than <paramref name="limit"/> rows.
    /// </summary>
    Task<SavedWriteResult> SaveAsync(
        Guid organizationId, Guid accountId, Guid messageId, DateTimeOffset now, bool setReminder, DateTimeOffset? remindAt, int limit,
        CancellationToken cancellationToken);

    /// <summary>Removes the account's rows for the messages; whether there was one.</summary>
    Task<bool> RemoveAsync(Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>The pending reminders of the account's saved messages among <paramref name="messageIds"/>, in one statement (a saved one without a reminder maps to null).</summary>
    Task<IReadOnlyDictionary<Guid, DateTimeOffset?>> GetAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>
    /// One page of the saved list in one statement, leaving out what the account cannot read now and deleted messages. <paramref name="reminders"/> keeps only
    /// pending reminders, soonest first (the cursor is a time and an id after which to continue); otherwise newest saved first. Returns at most
    /// <paramref name="count"/> rows. Under a plan limit (<paramref name="visibleFrom"/>) messages the plan hides are left out.
    /// </summary>
    Task<IReadOnlyList<SavedItem>> ListAsync(
        Guid organizationId, Guid accountId, bool reminders, DateTimeOffset cursorAt, Guid cursorId, int count, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);

    /// <summary>Whether the account's row for the message still has its fired reminder (claimed, not cleared or replaced since).</summary>
    Task<bool> HasFiredReminderAsync(Guid organizationId, Guid accountId, Guid messageId, DateTimeOffset claimedAt, CancellationToken cancellationToken);

    /// <summary>Drops a fired reminder (the message could not be read any more, or the saved row went): the row, if any, stays saved without a reminder.</summary>
    Task DropFiredReminderAsync(Guid organizationId, Guid accountId, Guid messageId, DateTimeOffset claimedAt, CancellationToken cancellationToken);
}
