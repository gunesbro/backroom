namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// <c>messaging.read_states</c> in the current unit of work (row-level security limits it to the entered organization). Every statement
/// names the account, so one person's rows are never read or written for another.
/// </summary>
internal interface IReadStateStore
{
    /// <summary>The account's row for the conversation, locked until the unit of work ends; <see langword="null"/> if there is none yet.</summary>
    Task<ReadState?> LockAsync(Guid accountId, Guid conversationId, CancellationToken cancellationToken);

    /// <summary>
    /// The read position of an account without a row: where its open membership started (<c>joined_seq</c>), so history from before it
    /// joined is not unread; 0 without an open membership (a reader of a public channel who has not joined).
    /// </summary>
    Task<long> DefaultLastReadSeqAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>Writes the first row; <see langword="false"/> if a concurrent request wrote one first (nothing is written then).</summary>
    Task<bool> InsertAsync(Guid organizationId, Guid accountId, Guid conversationId, ReadState state, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Overwrites the row the caller locked with <see cref="LockAsync"/>.</summary>
    Task UpdateAsync(Guid accountId, Guid conversationId, ReadState state, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// A send by the account: its read position moves forward to <paramref name="seq"/> (never back; the version stays, so another device's
    /// automatic read is not made stale; <c>seen_seq</c> stays, owner decision 20), in one statement.
    /// </summary>
    Task AdvanceOnSendAsync(Guid organizationId, Guid accountId, Guid conversationId, long seq, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// The account's open memberships (threads aside) after <paramref name="after"/> by conversation id that have messages after its read
    /// state, at most <paramref name="count"/>, in conversation id order.
    /// </summary>
    Task<IReadOnlyList<UnreadMembership>> ListUnreadMembershipsAsync(Guid organizationId, Guid accountId, Guid after, int count, CancellationToken cancellationToken);

    /// <summary>
    /// Marks the conversations read up to their newest message (explicit: the version is bumped; the position never moves back), in one
    /// statement; <c>seen_seq</c> stays (owner decision 20).
    /// </summary>
    Task<IReadOnlyList<MarkedRead>> MarkReadAsync(Guid organizationId, Guid accountId, IReadOnlyList<UnreadMembership> conversations, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// For each advance, the authors other than <paramref name="readerAccountId"/> of messages in the range (deleted ones aside), each
    /// with their newest message in it, in one grouped statement. Only the newest 1,000 messages of each range are looked at.
    /// </summary>
    Task<IReadOnlyList<SeenAuthor>> SeenAuthorsAsync(Guid readerAccountId, IReadOnlyList<SeenAdvance> advances, CancellationToken cancellationToken);

    /// <summary>The message's conversation, author and place, or <see langword="null"/> if the organization has no such message.</summary>
    Task<SeenTarget?> FindSeenTargetAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>How many people other than the author have seen up to <paramref name="seq"/> in the conversation.</summary>
    Task<int> CountSeenAsync(Guid conversationId, long seq, Guid authorAccountId, CancellationToken cancellationToken);

    /// <summary>Who other than the author has seen up to <paramref name="seq"/>, by account id, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<Guid>> ListSeenAsync(Guid conversationId, long seq, Guid authorAccountId, int max, CancellationToken cancellationToken);
}
