using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Attachments;
using Backroom.Modules.Messaging.Application.Channels;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.History;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Polls;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Messages, plain and rich text (docs/contracts/phase-1.md, flow 4, steps 2 and 3; docs/contracts/phase-2.md, flow 2). The endpoint has checked the organization
/// membership; reading and writing also need read access to the conversation (<see cref="ConversationAccess.CanRead"/>:
/// every active member for an open public channel, open members for every other kind), checked first, so nothing,
/// not even an idempotent repeat, answers for a conversation the account cannot read. Posting also needs an open
/// membership (docs/contracts/phase-2.md, "HTTP APIs": a public channel is joined first). The message and
/// its outbox row are written in the request unit of work; the live event is held until it commits.
/// <para>
/// Sequence numbers (docs/contracts/phase-2.md, "Sequence numbers"; docs/adr/0011): every answer with a number carries
/// the cell's confirmed epoch, and a read that presents a cursor is refused with <see cref="ResyncRequired"/> when its
/// epoch is missing or different, or when the cursor is ahead of the conversation's change counter (the client saw
/// numbers this database does not have: a restore or a failover).
/// </para>
/// </summary>
internal sealed partial class MessageService(
    IMessageStore messages,
    IChannelStore channels,
    IConversationStore conversations,
    IOutbox outbox,
    AfterCommitLiveEvents liveEvents,
    IIdGenerator ids,
    IOrganizationContext context,
    ICellEpoch cellEpoch,
    RichText richText,
    MessageEdit messageEdit,
    MessageReply messageReply,
    MessageReactions messageReactions,
    MessagePins messagePins,
    IPollStore pollStore,
    PollsFeature pollsFeature,
    ISavedStore savedItems,
    SavedItemsFeature savedFeature,
    ReadStateService readStateService,
    ThreadsFeature threads,
    FeedPending feedPending,
    IThreadStore threadStore,
    IOrganizationPermissionCheck permissions,
    IMemberNames memberNames,
    TimeProvider timeProvider,
    HistoryBoundaries boundaries,
    MessageAttachments attachmentLoader,
    AttachmentsFeature attachmentsFeature,
    IFileAttachments fileAttachments,
    ILogger<MessageService> logger)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>The longest epoch a client may present (docs/contracts/phase-2.md, "Sequence numbers").</summary>
    public const int MaxEpochLength = 32;

    /// <summary>The kind of a plain message in live payloads (docs/contracts/phase-2.md, "Data": <c>text|poll|thread_broadcast</c>).</summary>
    private const string TextKind = "text";

    private static readonly Dictionary<Guid, string> s_noNames = [];

    public static readonly Error ConversationNotFound = MembershipService.ConversationNotFound;

    public static readonly Error NotMember =
        Error.Forbidden("messaging.not_a_member", "Join the channel to post in it.");

    public static readonly Error MessageInvalid =
        Error.Validation("messaging.message_invalid", "The message needs a client message id and valid text or blocks of 1 to 4000 characters; the reason names what was refused.");

    public static readonly Error ReplyUnavailable =
        Error.Forbidden("messaging.message_reply_unavailable", "Replying with a quote is not available yet.");

    public static readonly Error ReplyInvalid =
        Error.Validation("messaging.reply_invalid", "A reply must quote an existing message of the same conversation that is not deleted; the reason names what was refused.");

    public static readonly Error PageInvalid =
        Error.Validation("messaging.page_invalid", "Use only one of before, after, changed_after and around, a cursor of 0 or more, and a page size between 1 and 100.");

    public static readonly Error ResyncRequired =
        Error.Conflict("messaging.resync_required", "The cursor does not belong to this cell's current state; run a full resync.");

    /// <summary>The cell has no confirmed epoch, so no sequence number can be handed out; the endpoint answers 503.</summary>
    public static readonly Error EpochUnconfirmed =
        Error.Unexpected("cell.epoch_unconfirmed", "The cell has not confirmed its epoch with the control plane yet.");

    /// <summary>
    /// Sends a message: rich text as <paramref name="blocks"/> (validated against the closed schema; the text, the
    /// mention rows and the link rows are derived from them, and a <paramref name="text"/> sent along is not read), or
    /// plain <paramref name="text"/> (the blocks are derived: one paragraph).
    /// </summary>
    public async Task<Result<SentMessage>> SendAsync(
        Guid authorAccountId, Guid conversationId, Guid? clientMessageId, string? text, JsonElement? blocks, Guid? replyToMessageId, IReadOnlyList<Guid>? attachments, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        if (clientMessageId is not { } clientId || clientId == Guid.Empty)
        {
            return MessageInvalid.WithReason("client_message_id");
        }

        // A reply is never stripped to a plain message: with the flag off the whole send is refused.
        if (replyToMessageId is not null && !messageReply.Enabled)
        {
            return ReplyUnavailable;
        }

        if (replyToMessageId == Guid.Empty)
        {
            return ReplyInvalid.WithReason("reply.id");
        }

        if (CheckAttachments(attachments, out var fileIds) is { } attachmentRefusal)
        {
            return attachmentRefusal;
        }

        // Everything that needs no data is checked first. Blocks are a closed schema: nothing is dropped silently.
        ParsedBlocks? parsed = null;
        string? prepared = null;
        var filesOnly = fileIds.Count > 0 && IsEmptyBody(text, blocks);
        if (filesOnly)
        {
            // A message of files only: no text, empty blocks (a send with files needs no words).
            parsed = new ParsedBlocks([], [], []);
            prepared = string.Empty;
        }
        else if (blocks is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } received)
        {
            if (!richText.Enabled)
            {
                return MessageInvalid.WithReason("blocks.disabled");
            }

            if (MessageBlocks.Parse(received, out parsed) is { } refused)
            {
                return refused;
            }
        }
        else if (!MessageText.TryPrepare(text, out prepared))
        {
            return MessageInvalid.WithReason("text");
        }

        var access = await conversations.FindAsync(organizationId, conversationId, authorAccountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return ConversationNotFound;
        }

        // A reply goes through the replies route, which keeps the root's summary (Phase 2 step 12).
        if (access.IsThread)
        {
            return ThreadInvalid.WithReason("conversation.thread");
        }

        // Archived conversations are read-only.
        if (access.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!access.IsMember)
        {
            return NotMember;
        }

        // Answered from the write fence's cached lookup: no statement of its own on the send path.
        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // A repeat (a retry after a lost answer) is answered before any lock is taken. This and the unique index rely on
        // READ COMMITTED (the default, checked by a test): a concurrent repeat that waits for the first send to commit
        // then sees its row.
        if (await messages.FindAsync(conversationId, authorAccountId, clientId, cancellationToken) is { } stored)
        {
            return new SentMessage(await WithReactionsAsync(authorAccountId, await HideQuoteAsync(conversationId, stored, cancellationToken), cancellationToken), Created: false, epoch);
        }

        // The quoted message (docs/contracts/phase-2.md, flow 2): one read, after the repeat check so a retry still gets its stored message
        // although the original was deleted meanwhile. The sender reads this conversation (checked above), so a message of the same
        // conversation shows them nothing new; one of another conversation or an unknown one answers the same, never revealing it exists.
        MessageQuote? quote = null;
        Guid? quotedAuthor = null;
        if (replyToMessageId is { } replyId)
        {
            var (refusal, resolved) = await ResolveQuoteAsync(replyId, conversationId, cancellationToken);
            if (refusal is not null)
            {
                return refusal;
            }

            quote = resolved;
            quotedAuthor = resolved!.AuthorAccountId;
        }

        // Mentions (docs/contracts/phase-2.md, flow 2): every mentioned account must be an active member, whose name
        // goes into the derived text. A mention row is written only for those who can read the conversation, so a
        // person mentioned in a conversation they are not in gets nothing from it. Both reads run before the row lock.
        IReadOnlyList<Guid> mentionedReaders = [];
        if (parsed is null)
        {
            prepared = prepared ?? throw new InvalidOperationException("A send without blocks has a prepared text.");
            parsed = MessageBlocks.FromPlainText(prepared);
        }
        else if (!filesOnly)
        {
            var (refusal, derivedText, readers) = await ResolveContentAsync(organizationId, conversationId, parsed, cancellationToken);
            if (refusal is not null)
            {
                return refusal;
            }

            prepared = derivedText;
            mentionedReaders = readers;
        }

        prepared = prepared ?? throw new InvalidOperationException("The body has its text by now.");

        var now = StoredTime.Now(timeProvider);

        // Takes the conversation row lock until commit: the change counter follows commit order, which catch-up relies
        // on (docs/adr/0012). A new message's number is its seq, its version_seq and the conversation's last_message_seq.
        if (await channels.NextSequenceAsync(organizationId, conversationId, now, cancellationToken) is not { } seq)
        {
            return ConversationNotFound;
        }

        // A delete takes this same row lock, so a delete that committed between the first read and the lock is visible now: read again.
        // A refusal rolls the whole request back (the endpoint rolls back on an error), so last_message_seq does not move and nothing is
        // announced or notified for a deleted original; the quote of the answer, of the live event and of the notification is the fresh one.
        if (replyToMessageId is { } lockedReplyId)
        {
            var (refusal, resolved) = await ResolveQuoteAsync(lockedReplyId, conversationId, cancellationToken);
            if (refusal is not null)
            {
                return refusal;
            }

            quote = resolved;
            quotedAuthor = resolved!.AuthorAccountId;
        }

        var message = new NewMessage(ids.NewId(), organizationId, conversationId, seq, authorAccountId, clientId, prepared, MessageBlocks.ToJson(parsed.Blocks), now, replyToMessageId);
        if (await messages.AddAsync(message, cancellationToken) is not { } storedBlocks)
        {
            // Another send of the same client message id committed between the check above and the lock; the first stays
            // (the change number taken here is left unused: sequences have gaps, clients never assume otherwise). The
            // statement that took it also announced a newest message that was not stored: put that back, under the row
            // lock this transaction still holds, so last_message_seq always names a stored message.
            await channels.RestoreLastMessageAsync(organizationId, conversationId, cancellationToken);
            var existing = await messages.FindAsync(conversationId, authorAccountId, clientId, cancellationToken)
                ?? throw new InvalidOperationException("The message exists by its unique index but could not be read.");
            return new SentMessage(await WithReactionsAsync(authorAccountId, await HideQuoteAsync(conversationId, existing, cancellationToken), cancellationToken), Created: false, epoch);
        }

        // The files, in the same transaction and under the same row lock: a refusal rolls the whole request back (the message, its number, everything).
        var (attachRefusal, attachedFiles) = await AttachAsync(organizationId, authorAccountId, [conversationId], message.Id, message.CreatedAt, fileIds, cancellationToken);
        if (attachRefusal is not null)
        {
            return attachRefusal;
        }

        if (mentionedReaders.Count > 0)
        {
            await messages.AddMentionsAsync(organizationId, conversationId, message.Id, mentionedReaders, cancellationToken);
        }

        if (parsed.Links.Count > 0)
        {
            await messages.AddLinksAsync(organizationId, conversationId, message.Id, parsed.Links, now, cancellationToken);
        }

        // Sending advances the sender's own read state in this transaction (docs/adr/0011, "Own messages"; behind Features:ReadState).
        await readStateService.AdvanceOnSendAsync(organizationId, authorAccountId, conversationId, seq, cancellationToken);

        // Only a send that can produce feed rows (a quote of someone else, a mention, a DM) marks itself pending (docs/adr/0011); the feed writer
        // removes the mark with the rows. A channel message that mentions and quotes nobody costs the feed nothing.
        var postedEventId = ids.NewId();
        if (feedPending.Enabled
            && ((quotedAuthor is { } quoted && quoted != authorAccountId) || mentionedReaders.Count > 0 || access.Kind is ConversationKinds.Dm or ConversationKinds.GroupDm))
        {
            await feedPending.RecordAsync(organizationId, postedEventId, now, cancellationToken);
        }

        await outbox.AddAsync(
            new MessagePosted(postedEventId, organizationId, now, conversationId, message.Id, authorAccountId, now, access.Kind, seq, ReplyToAuthorAccountId: quotedAuthor),
            cancellationToken);
        liveEvents.Add(new MessagePostedV2Payload(
            organizationId,
            conversationId,
            new LiveMessageV2(
                message.Id, seq, seq, TextKind, clientId, authorAccountId, MessageBlocks.ToLive(parsed.Blocks), prepared, now, ToLive(quote),
                Attachments: attachmentLoader.Enabled ? MessageAttachments.ToLive(attachedFiles ?? []) : null),
            seq,
            epoch));

        // The quoted message's author is told (docs/contracts/phase-2.md, flow 2): not when replying to oneself, and only if they can still read the
        // conversation. Ids only; Notifications applies the person's settings and the read check again.
        // With Features:ActivityFeed on, the feed writer decides instead (a mention wins over the quote, one row per person) and writes this
        // event itself, so nobody is notified twice.
        if (!feedPending.Enabled && quotedAuthor is { } author && author != authorAccountId
            && (await conversations.FilterReadersAsync(organizationId, conversationId, [author], cancellationToken)).Count > 0)
        {
            await outbox.AddAsync(
                new ActivityAdded(ids.NewId(), organizationId, now, ActivityKinds.QuotedReply, conversationId, message.Id, authorAccountId, [author]),
                cancellationToken);
        }

        LogPosted(logger, message.Id, conversationId, organizationId, authorAccountId);
        return new SentMessage(new MessageEntry(message.Id, seq, seq, clientId, authorAccountId, prepared, storedBlocks, now, DeletedAt: null, ReplyTo: quote, Reactions: messageReactions.Enabled ? [] : null, Pinned: messagePins.Enabled ? PinState.NotPinned : null, Kind: threads.Enabled || pollsFeature.Enabled ? MessageKinds.Text : null, Attachments: attachmentLoader.Enabled ? attachedFiles ?? [] : null), Created: true, epoch);
    }

    /// <summary>
    /// One page: history by <paramref name="before"/> (newest first, the default) or <paramref name="after"/> (oldest
    /// first), or catch-up by <paramref name="changedAfter"/> (everything whose latest change is newer: new and changed
    /// messages and tombstones, in the order of the changes). Tombstones are part of every page.
    /// </summary>
    public async Task<Result<MessagePage>> ListAsync(
        Guid accountId, Guid conversationId, string? epoch, long? before, long? after, long? changedAfter, int? limit, CancellationToken cancellationToken)
    {
        var pageSize = limit ?? DefaultPageSize;
        var cursors = (before is null ? 0 : 1) + (after is null ? 0 : 1) + (changedAfter is null ? 0 : 1);
        if (pageSize is < 1 or > MaxPageSize || cursors > 1 || before < 0 || after < 0 || changedAfter < 0)
        {
            return PageInvalid;
        }

        // Before anything about the epoch: an unreadable conversation answers the same whatever the cursor says.
        var access = await conversations.FindAsync(OrganizationId, conversationId, accountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return ConversationNotFound;
        }

        if (await EpochAsync(cancellationToken) is not { } current)
        {
            return EpochUnconfirmed;
        }

        // A presented epoch must be the current one. A cursor needs one: always for changed_after (new with the epoch),
        // and for before and after.
        var epochRequired = changedAfter is not null || cursors == 1;
        if (epoch is null ? epochRequired : epoch.Length > MaxEpochLength || !string.Equals(epoch, current, StringComparison.Ordinal))
        {
            return ResyncRequired;
        }

        // Every number a client holds was at most the counter when it was handed out, and the counter never goes back.
        // ("before" is exclusive, so the number after the newest change is still a cursor the server could have implied.)
        if (after > access.ChangeSeq || changedAfter > access.ChangeSeq || before - 1 > access.ChangeSeq)
        {
            return ResyncRequired;
        }

        // The plan's boundary (docs/contracts/phase-2.md, flow 12): every read below passes its number into the same statement, so no
        // message below it is read; a cursor below it is no error (the messages exist), the page simply starts or stops at the boundary.
        var boundary = await boundaries.GetAsync(conversationId, cancellationToken);
        var visibleFromSeq = boundary?.VisibleFromSeq ?? 0;

        // One more than asked for tells whether another page follows.
        IReadOnlyList<MessageEntry> found;
        if (changedAfter is { } changed)
        {
            found = await messages.ListChangedAfterAsync(conversationId, changed, pageSize + 1, accountId, visibleFromSeq, cancellationToken);
            var changedPage = found.Count > pageSize ? [.. found.Take(pageSize)] : found;
            return new MessagePage(
                await WithReactionsAsync(accountId, HideQuotes(changedPage, boundary), cancellationToken), found.Count > pageSize ? found[pageSize - 1].VersionSeq : null, current, boundary);
        }

        found = after is { } forward
            ? await messages.ListAfterAsync(conversationId, forward, pageSize + 1, accountId, visibleFromSeq, cancellationToken)
            : await messages.ListBeforeAsync(conversationId, before ?? long.MaxValue, pageSize + 1, accountId, visibleFromSeq, cancellationToken);
        var page = found.Count > pageSize ? [.. found.Take(pageSize)] : found;

        // Backwards, the boundary is reached when the page ends with hidden messages below it; forwards, when the cursor lay below it.
        var reached = boundary is { HiddenExist: true }
            && (after is { } start ? start < boundary.VisibleFromSeq - 1 : found.Count <= pageSize);
        return new MessagePage(
            await WithReactionsAsync(accountId, HideQuotes(page, boundary), cancellationToken), found.Count > pageSize ? found[pageSize - 1].Seq : null, current, boundary, reached);
    }

    /// <summary>A reply whose original the plan hides shows the quote as deleted (docs/contracts/phase-2.md, step 20): its id only, nothing of its content or author.</summary>
    private static IReadOnlyList<MessageEntry> HideQuotes(IReadOnlyList<MessageEntry> entries, HistoryBoundary? boundary) =>
        boundary is null || !entries.Any(entry => entry.ReplyTo is { Seq: { } seq } && boundary.Hides(seq))
            ? entries
            : [.. entries.Select(entry => entry.ReplyTo is { Seq: { } seq } quote && boundary.Hides(seq) ? entry with { ReplyTo = MessageQuote.OfDeleted(quote.MessageId) } : entry)];

    /// <summary>The same for one message whose conversation is known.</summary>
    private async Task<MessageEntry> HideQuoteAsync(Guid conversationId, MessageEntry entry, CancellationToken cancellationToken) =>
        entry.ReplyTo is { Seq: { } seq } quote && await boundaries.HidesAsync(conversationId, seq, cancellationToken)
            ? entry with { ReplyTo = MessageQuote.OfDeleted(quote.MessageId) }
            : entry;

    private async Task<(Error? Refusal, MessageQuote? Quote)> ResolveQuoteAsync(Guid replyId, Guid conversationId, CancellationToken cancellationToken)
    {
        // A message the plan hides answers as an unknown one (docs/contracts/phase-2.md, flow 12: writes that target it are refused like an unknown message).
        var source = await messages.FindQuoteSourceAsync(replyId, cancellationToken);
        if (source is null || source.ConversationId != conversationId || await boundaries.HidesAsync(conversationId, source.Seq, cancellationToken))
        {
            return (ReplyInvalid.WithReason("reply.not_found"), null);
        }

        return source.Deleted
            ? (ReplyInvalid.WithReason("reply.deleted"), null)
            : (null, MessageQuote.Of(replyId, source.AuthorAccountId, source.Text ?? string.Empty));
    }

    private static LiveQuote? ToLive(MessageQuote? quote) =>
        quote is null ? null : new LiveQuote(quote.MessageId, quote.AuthorAccountId, quote.Text, quote.Deleted);

    private async ValueTask<string?> EpochAsync(CancellationToken cancellationToken) =>
        await cellEpoch.ConfirmedEpochAsync(cancellationToken) is { } epoch ? epoch.ToString(CultureInfo.InvariantCulture) : null;

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids only: never the text.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Message {MessageId} posted in conversation {ConversationId} of organization {OrganizationId} by account {AccountId}.")]
    private static partial void LogPosted(ILogger logger, Guid messageId, Guid conversationId, Guid organizationId, Guid accountId);
}
