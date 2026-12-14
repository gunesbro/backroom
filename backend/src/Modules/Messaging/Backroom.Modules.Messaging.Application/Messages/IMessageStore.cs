using Backroom.Modules.Messaging.Application.Forwarding;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>Messages in the current unit of work, which row-level security limits to the entered organization.</summary>
internal interface IMessageStore
{
    /// <summary>
    /// Adds the message and returns its blocks as stored; <see langword="null"/> if the author had already sent that client message id to the conversation
    /// (the unique index decides, so concurrent repeats cannot both be stored).
    /// </summary>
    Task<string?> AddAsync(NewMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Adds a forwarded copy (Phase 2 step 16); <see langword="false"/> if the author had already stored that client message id in the conversation (the unique
    /// index decides). The caller holds the conversation row lock and took the number.
    /// </summary>
    Task<bool> AddForwardAsync(NewForward copy, CancellationToken cancellationToken);

    /// <summary>The originals among <paramref name="originalIds"/> as the forward shape of their copies needs them, for the reader: one statement of primary-key probes, at most 100 ids.</summary>
    Task<IReadOnlyList<ForwardOrigin>> ListForwardOriginsAsync(IReadOnlyCollection<Guid> originalIds, Guid readerAccountId, DateTimeOffset? visibleFrom, CancellationToken cancellationToken);

    /// <summary>The copies of <paramref name="originalId"/> the author stored with these client message ids (<paramref name="conversationIds"/> and <paramref name="clientMessageIds"/> pair up), a copy deleted since included (a retry returns what the first call stored): one statement on the unique index.</summary>
    Task<IReadOnlyList<ForwardedCopyRef>> FindCopiesAsync(Guid authorAccountId, Guid originalId, IReadOnlyList<Guid> conversationIds, IReadOnlyList<Guid> clientMessageIds, CancellationToken cancellationToken);

    /// <summary>How many live (not deleted) copies the original has, counted up to <see cref="ForwardingFeature.MaxCopiesPerOriginal"/> + 1.</summary>
    Task<int> CountLiveCopiesAsync(Guid organizationId, Guid originalId, CancellationToken cancellationToken);

    /// <summary>The original's live copies after (<paramref name="afterConversationId"/>, <paramref name="afterId"/>) in conversation order, at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<ForwardedCopy>> ListLiveCopiesAsync(Guid organizationId, Guid originalId, Guid afterConversationId, Guid afterId, int count, CancellationToken cancellationToken);

    /// <summary>Takes the transaction-level advisory lock of one original: the forward path and the worker's refresh of its copies take it first (then the conversation rows in ascending order), so a refresh never misses a forward that has not committed.</summary>
    Task LockOriginalAsync(Guid originalId, CancellationToken cancellationToken);

    /// <summary>Records that the message mentions the accounts (each once), all of whom can read the conversation.</summary>
    Task AddMentionsAsync(Guid organizationId, Guid conversationId, Guid messageId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);

    /// <summary>Records the web addresses the message links to (each once), in their order in the message.</summary>
    Task AddLinksAsync(Guid organizationId, Guid conversationId, Guid messageId, IReadOnlyList<MessageLink> links, DateTimeOffset createdAt, CancellationToken cancellationToken);

    /// <summary>The message the author sent to the channel with that client message id, if any. Every read of messages here is as the reader (the author for this one): a root's <c>thread.following</c> is that account's own state, from the same statement.</summary>
    Task<MessageEntry?> FindAsync(Guid channelId, Guid authorAccountId, Guid clientMessageId, CancellationToken cancellationToken);

    /// <summary>The message (a tombstone included) if it is in the conversation and not below <paramref name="visibleFromSeq"/> (the plan's boundary; 0 when nothing is hidden), else <see langword="null"/>: unknown and foreign ids look the same.</summary>
    Task<MessageEntry?> FindInConversationAsync(Guid conversationId, Guid messageId, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken);

    /// <summary>Messages (tombstones included) with a sequence number below <paramref name="before"/>, newest first, at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<MessageEntry>> ListBeforeAsync(Guid channelId, long before, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken);

    /// <summary>Messages (tombstones included) with a sequence number above <paramref name="after"/>, oldest first, at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<MessageEntry>> ListAfterAsync(Guid channelId, long after, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken);

    /// <summary>Messages whose latest change has a number above <paramref name="changedAfter"/> (tombstones included), in the order of those changes, at most <paramref name="count"/>.</summary>
    Task<IReadOnlyList<MessageEntry>> ListChangedAfterAsync(Guid conversationId, long changedAfter, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken);

    /// <summary>The live (not deleted) messages among <paramref name="messageIds"/> with their conversation and text; unknown ones are left out.</summary>
    Task<IReadOnlyList<MessagePreviewSource>> ListForPreviewAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>
    /// The message's conversation, author and whether it is deleted, with what threads need (its kind, the thread of a root, the reply a
    /// reference row shows, the parent of a reply's thread and a reply's reference row), or <see langword="null"/> if the organization has no
    /// message with that id.
    /// </summary>
    Task<MessageHead?> FindHeadAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Adds a <c>thread_broadcast</c> row ("also send to channel"). The caller holds the parent's row lock and took its number.</summary>
    Task AddBroadcastAsync(NewBroadcast row, CancellationToken cancellationToken);

    /// <summary>
    /// Counts a new reply on the root: its <c>thread_id</c>, <c>reply_count</c> + 1, <c>last_reply_at</c> and <c>version_seq</c>. Returns the new
    /// reply count, or <see langword="null"/> if the root is not a text message, or is deleted while <paramref name="threadExisted"/> is
    /// <see langword="false"/> (a thread is never created under a tombstone; an existing one stays). The caller holds the parent's row lock.
    /// </summary>
    Task<int?> UpdateThreadSummaryAsync(Guid rootMessageId, Guid threadId, DateTimeOffset lastReplyAt, long versionSeq, bool threadExisted, CancellationToken cancellationToken);

    /// <summary>The message a reply would quote (conversation, author, deleted, text up to 400 characters), or <see langword="null"/> if the organization has none.</summary>
    Task<QuoteSource?> FindQuoteSourceAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>
    /// Rewrites the content of a message that is not deleted: text, blocks, <c>version_seq</c> and <c>edited_at</c>. Returns the
    /// message as stored, or <see langword="null"/> if it is deleted. The caller holds the conversation row lock.
    /// </summary>
    Task<MessageEntry?> EditAsync(Guid messageId, long versionSeq, string text, string blocks, DateTimeOffset editedAt, Guid readerAccountId, CancellationToken cancellationToken);

    /// <summary>Removes the message's mention rows and returns the accounts they named.</summary>
    Task<IReadOnlyList<Guid>> DeleteMentionsAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Removes the message's link rows.</summary>
    Task DeleteLinksAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>
    /// Turns the message into its tombstone in one statement: content erased (<c>text</c>, <c>blocks</c>, <c>edited_at</c>), its mention and link rows
    /// deleted, <c>deleted_at</c> and <c>version_seq</c> set. <see langword="false"/> if it was already deleted. The caller holds the conversation row lock.
    /// </summary>
    Task<bool> DeleteAsync(Guid messageId, long versionSeq, DateTimeOffset deletedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Adds the reaction in one statement that also checks the limits against the stored rows and the message's summary (so the caller
    /// must hold the conversation row lock: the limits are exact only while changes to the message run one at a time).
    /// </summary>
    Task<ReactionAdd> AddReactionAsync(Guid organizationId, Guid messageId, Guid accountId, string emoji, DateTimeOffset createdAt, CancellationToken cancellationToken);

    /// <summary>Removes the account's reaction; <see langword="false"/> if there was none.</summary>
    Task<bool> RemoveReactionAsync(Guid messageId, Guid accountId, string emoji, CancellationToken cancellationToken);

    /// <summary>The emoji's entry of the message's stored reaction summary, <see langword="null"/> if no one reacted with it: one small value, never the whole summary.</summary>
    Task<StoredReaction?> ReadReactionEntryAsync(Guid messageId, string emoji, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the emoji's entry of a live message's stored summary with <paramref name="entry"/> (removes it when <see langword="null"/>),
    /// puts the entries in their order, sets the message's <c>version_seq</c> and returns the new summary (empty when nobody reacted). Done in
    /// one statement on the server with only the changed entry as a parameter. The caller holds the conversation row lock.
    /// </summary>
    Task<IReadOnlyList<ReactionSummary>> ReplaceReactionEntryAsync(Guid messageId, long versionSeq, string emoji, StoredReaction? entry, CancellationToken cancellationToken);

    /// <summary>The earliest reactors with the emoji (at most 3, by time then account id): an index range read of three rows.</summary>
    Task<IReadOnlyList<Reactor>> ListEarliestReactorsAsync(Guid messageId, string emoji, CancellationToken cancellationToken);

    /// <summary>The (message, emoji) pairs among <paramref name="messageIds"/> the account reacted with: one statement for a page (primary key range per message).</summary>
    Task<IReadOnlyList<(Guid MessageId, string Emoji)>> ListReactedByAsync(IReadOnlyCollection<Guid> messageIds, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Pins the message in one statement that also checks the limit of 100 per conversation against the stored rows, so the caller must hold the
    /// conversation row lock (the limit is exact only while changes to the conversation's pins run one at a time).
    /// </summary>
    Task<PinAdd> AddPinAsync(Guid organizationId, Guid conversationId, Guid messageId, Guid accountId, DateTimeOffset pinnedAt, CancellationToken cancellationToken);

    /// <summary>Removes the message's pin; <see langword="false"/> if it was not pinned.</summary>
    Task<bool> RemovePinAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Sets the version number of a live message after a change that is not an edit (a pin change). The caller holds the conversation row lock.</summary>
    Task SetVersionAsync(Guid messageId, long versionSeq, CancellationToken cancellationToken);

    /// <summary>
    /// The conversation's pinned messages (each carrying its pin), newest pin first by <c>(pinned_at, message_id)</c> strictly after the keyset position
    /// (<paramref name="beforeAt"/>, <paramref name="beforeId"/>), at most <paramref name="count"/>: one statement on <c>pins_conversation_idx</c> with the messages joined by primary key.
    /// </summary>
    Task<IReadOnlyList<MessageEntry>> ListPinsAsync(Guid conversationId, DateTimeOffset beforeAt, Guid beforeId, int count, Guid readerAccountId, long visibleFromSeq, CancellationToken cancellationToken);

    /// <summary>Records the files the message carries, in their order (positions from 1): one statement. The files were attached by <c>IFileAttachments</c> in the same unit of work.</summary>
    Task AddAttachmentsAsync(Guid organizationId, Guid messageId, IReadOnlyList<Guid> fileIds, CancellationToken cancellationToken);

    /// <summary>The attachment rows of the messages (in message and position order): one statement on the primary key, at most 1,000 ids.</summary>
    Task<IReadOnlyList<AttachmentRow>> ListAttachmentsAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>The live message that carries the file and its live forwarded copies, at most <paramref name="limit"/> rows (the copy cap is 100); none when no live message carries it.</summary>
    Task<IReadOnlyList<FileCarrier>> FindFileCarriersAsync(Guid organizationId, Guid fileId, int limit, CancellationToken cancellationToken);

    /// <summary>The message that carries the file (its attachment row), or <see langword="null"/> if none does. Nothing is changed.</summary>
    Task<Guid?> FindAttachmentMessageAsync(Guid organizationId, Guid fileId, CancellationToken cancellationToken);

    /// <summary>Removes the attachment row of a deleted file and returns the message that carried it, or <see langword="null"/> if no live message did.</summary>
    Task<Guid?> RemoveAttachmentAsync(Guid organizationId, Guid fileId, CancellationToken cancellationToken);
}
