using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Attachments;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Threads (docs/contracts/phase-2.md, flow 1 "Threads"; docs/adr/0011, "A thread reply on an old root"; HTTP
/// <c>POST .../conversations/{id}/messages/{rootId}/replies</c>). A thread is a conversation of kind <c>thread</c> under a root message of a
/// channel, DM or group DM, created by the first reply; its read access is the parent's (<see cref="ConversationAccess.CanRead"/>) and it keeps
/// its own change counter. A reply takes a number in the thread's counter and the root's summary (reply count, latest reply) takes one in
/// the parent's, in the same transaction, so a client that synced the parent sees the root change however far back it is.
/// <para>
/// <b>Lock order:</b> a change that touches a thread and its parent locks the thread's row first and the parent's second, everywhere (a
/// reply, and an edit, delete, reaction or pin of a reply that was also sent to the channel). A change to the parent alone (a send, a delete
/// of the root) takes the parent's row only, so no two changes wait for each other in opposite orders.
/// </para>
/// <para>
/// <b>Also send to channel:</b> a <c>thread_broadcast</c> row in the parent shows the reply: it stores no content, reads show the reply's
/// content, edit time, reactions and pin, and a write naming the row acts on the reply. Every change of the reply also takes a number in the
/// parent for the row (so <c>changed_after</c> returns it) and announces itself for the row; deleting the reply leaves tombstones for both.
/// </para>
/// </summary>
internal sealed partial class MessageService
{
    public static readonly Error ThreadInvalid =
        Error.Validation("messaging.thread_invalid", "A thread starts at a text message of a channel, DM or group DM that is not deleted; the reason names what was refused.");

    /// <summary>Replies to <paramref name="rootMessageId"/> in <paramref name="conversationId"/>, creating its thread on the first reply.</summary>
    public async Task<Result<SentReply>> ReplyAsync(
        Guid authorAccountId, Guid conversationId, Guid rootMessageId, Guid? clientMessageId, string? text, JsonElement? blocks, bool alsoSendToChannel, IReadOnlyList<Guid>? attachments,
        CancellationToken cancellationToken)
    {
        if (!threads.Enabled)
        {
            return ThreadService.ThreadsUnavailable;
        }

        if (clientMessageId is not { } clientId || clientId == Guid.Empty)
        {
            return MessageInvalid.WithReason("client_message_id");
        }

        if (CheckAttachments(attachments, out var fileIds) is { } attachmentRefusal)
        {
            return attachmentRefusal;
        }

        // Everything that needs no data first; the body follows the rules of a send.
        ParsedBlocks? parsed = null;
        string? prepared = null;
        var filesOnly = fileIds.Count > 0 && IsEmptyBody(text, blocks);
        if (filesOnly)
        {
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

        var organizationId = OrganizationId;
        var access = await conversations.FindAsync(organizationId, conversationId, authorAccountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return ConversationNotFound;
        }

        // A reply in a thread is not a root of another thread.
        if (access.IsThread)
        {
            return ThreadInvalid.WithReason("root.in_thread");
        }

        if (access.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!access.IsMember)
        {
            return NotMember;
        }

        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // The root must be a message of this conversation: an unknown one and one of another conversation answer the same.
        if (await messages.FindHeadAsync(rootMessageId, cancellationToken) is not { } root || root.ConversationId != conversationId || await IsHiddenAsync(root, cancellationToken))
        {
            return MessageNotFound;
        }

        // Not a poll and not a reference row ("never a thread root"); a reference row shows a reply, which is in a thread already.
        if (!string.Equals(root.Kind, MessageKinds.Text, StringComparison.Ordinal))
        {
            return ThreadInvalid.WithReason("root.kind");
        }

        // A repeat is answered before any lock, like a send. Deleting a root keeps its thread, so only a new thread needs a live root.
        if (root.ThreadId is { } known && await messages.FindAsync(known, authorAccountId, clientId, cancellationToken) is { } stored)
        {
            return new SentReply(new SentMessage(await WithReactionsAsync(authorAccountId, stored, cancellationToken), Created: false, epoch), known);
        }

        if (root.ThreadId is null && root.Deleted)
        {
            return ThreadInvalid.WithReason("root.deleted");
        }

        // Mentions: readers of the thread are the readers of the parent.
        IReadOnlyList<Guid> mentionedReaders = [];
        if (parsed is null)
        {
            prepared = prepared ?? throw new InvalidOperationException("A reply without blocks has a prepared text.");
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

        // The thread: the root's, or a new one (a concurrent first reply may have created it meanwhile; then that one is used).
        var newThreadId = ids.NewId();
        var threadId = root.ThreadId ?? await conversations.CreateThreadAsync(organizationId, newThreadId, conversationId, rootMessageId, authorAccountId, now, cancellationToken);
        var threadExisted = root.ThreadId is not null || threadId != newThreadId;

        // The thread's row lock first (its next number is the reply's seq), then the parent's.
        if (await channels.NextSequenceAsync(organizationId, threadId, now, cancellationToken) is not { } seq)
        {
            return ConversationNotFound;
        }

        var reply = new NewMessage(ids.NewId(), organizationId, threadId, seq, authorAccountId, clientId, prepared, MessageBlocks.ToJson(parsed.Blocks), now);
        if (await messages.AddAsync(reply, cancellationToken) is not { } storedBlocks)
        {
            // A concurrent repeat committed first (see SendAsync): it stays, and so does its summary.
            await channels.RestoreLastMessageAsync(organizationId, threadId, cancellationToken);
            var existing = await messages.FindAsync(threadId, authorAccountId, clientId, cancellationToken)
                ?? throw new InvalidOperationException("The reply exists by its unique index but could not be read.");
            return new SentReply(new SentMessage(await WithReactionsAsync(authorAccountId, existing, cancellationToken), Created: false, epoch), threadId);
        }

        // A file of a reply was uploaded to the thread or to its parent conversation; either is this reply's conversation.
        var (attachRefusal, attachedFiles) = await AttachAsync(organizationId, authorAccountId, [threadId, conversationId], reply.Id, reply.CreatedAt, fileIds, cancellationToken);
        if (attachRefusal is not null)
        {
            return attachRefusal;
        }

        if (mentionedReaders.Count > 0)
        {
            await messages.AddMentionsAsync(organizationId, threadId, reply.Id, mentionedReaders, cancellationToken);
        }

        if (parsed.Links.Count > 0)
        {
            await messages.AddLinksAsync(organizationId, threadId, reply.Id, parsed.Links, now, cancellationToken);
        }

        // The parent's row lock: an archive or a delete of the root that committed meanwhile is visible now. A refusal rolls the whole
        // request back (the thread created above included).
        if (await conversations.TouchOpenAsync(organizationId, conversationId, cancellationToken) is not { } summarySeq)
        {
            return MembershipService.ConversationArchived;
        }

        if (await messages.UpdateThreadSummaryAsync(rootMessageId, threadId, now, summarySeq, threadExisted, cancellationToken) is not { } replyCount)
        {
            return ThreadInvalid.WithReason("root.deleted");
        }

        Guid? broadcastId = null;
        var broadcastClientId = Guid.Empty;
        long broadcastSeq = 0;
        if (alsoSendToChannel)
        {
            if (await channels.NextSequenceAsync(organizationId, conversationId, now, cancellationToken) is not { } rowSeq)
            {
                return MembershipService.ConversationArchived;
            }

            var row = new NewBroadcast(ids.NewId(), organizationId, conversationId, rowSeq, authorAccountId, ids.NewId(), now, reply.Id);
            await messages.AddBroadcastAsync(row, cancellationToken);
            await readStateService.AdvanceOnSendAsync(organizationId, authorAccountId, conversationId, rowSeq, cancellationToken);
            broadcastId = row.Id;
            broadcastClientId = row.ClientMessageId;
            broadcastSeq = rowSeq;
        }

        // Followers (docs/adr/0011): the replier (again after an explicit unfollow), the mentioned readers, and the root's author when the
        // thread starts, if they can read it. An explicit unfollow of the others stays.
        var followers = new SortedSet<Guid> { authorAccountId };
        followers.UnionWith(mentionedReaders);
        if (!threadExisted && root.AuthorAccountId != authorAccountId
            && (await conversations.FilterReadersAsync(organizationId, conversationId, [root.AuthorAccountId], cancellationToken)).Count > 0)
        {
            followers.Add(root.AuthorAccountId);
        }

        await threadStore.AddFollowersAsync(organizationId, threadId, [.. followers], authorAccountId, now, cancellationToken);

        // The replier's own read state in the thread moves to the reply (a thread has its own read state).
        await readStateService.AdvanceOnSendAsync(organizationId, authorAccountId, threadId, seq, cancellationToken);

        // Every reply can concern its thread's followers, so it always marks itself pending (docs/adr/0011).
        var postedEventId = ids.NewId();
        await feedPending.RecordAsync(organizationId, postedEventId, now, cancellationToken);
        await outbox.AddAsync(
            new MessagePosted(postedEventId, organizationId, now, conversationId, reply.Id, authorAccountId, now, access.Kind, seq, threadId, BroadcastMessageId: broadcastId),
            cancellationToken);

        // Thread events go to the parent's group with the thread id; replies are announced as MessagePosted.v2 like every send.
        var liveBlocks = MessageBlocks.ToLive(parsed.Blocks);
        var liveAttachments = attachmentLoader.Enabled ? MessageAttachments.ToLive(attachedFiles ?? []) : null;
        liveEvents.Add(new MessagePostedV2Payload(
            organizationId, conversationId,
            new LiveMessageV2(reply.Id, seq, seq, MessageKinds.Text, clientId, authorAccountId, liveBlocks, prepared, now, Attachments: liveAttachments),
            seq, epoch, threadId));
        liveEvents.Add(new ThreadSummaryChangedPayload(
            organizationId, conversationId, rootMessageId, threadId, replyCount, now.ToString("O", CultureInfo.InvariantCulture), summarySeq, summarySeq, epoch));
        if (broadcastId is { } rowId)
        {
            liveEvents.Add(new MessagePostedV2Payload(
                organizationId,
                conversationId,
                new LiveMessageV2(
                    rowId, broadcastSeq, broadcastSeq, MessageKinds.ThreadBroadcast, broadcastClientId, authorAccountId, liveBlocks, prepared, now,
                    BroadcastOf: new LiveBroadcast(reply.Id, threadId, rootMessageId), Attachments: liveAttachments),
                broadcastSeq,
                epoch));
        }

        LogReplied(logger, reply.Id, threadId, conversationId, organizationId, authorAccountId);
        var entry = new MessageEntry(
            reply.Id, seq, seq, clientId, authorAccountId, prepared, storedBlocks, now, DeletedAt: null,
            Reactions: messageReactions.Enabled ? [] : null, Pinned: messagePins.Enabled ? PinState.NotPinned : null, Attachments: attachmentLoader.Enabled ? attachedFiles ?? [] : null);
        return new SentReply(new SentMessage(entry, Created: true, epoch), threadId);
    }

    /// <summary>
    /// The message a write names: a <c>thread_broadcast</c> row stands for its reply (the row lives and dies with it). A message the plan hides is not
    /// found (docs/contracts/phase-2.md, flow 12: edit, delete, react, pin and save answer <c>404 messaging.message_not_found</c> as for an unknown one).
    /// </summary>
    private async Task<MessageHead?> FindTargetAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var head = await messages.FindHeadAsync(messageId, cancellationToken);
        head = head?.BroadcastOf is { } reply ? await messages.FindHeadAsync(reply, cancellationToken) : head;
        return head is null || await IsHiddenAsync(head, cancellationToken) ? null : head;
    }

    /// <summary>Whether the plan hides the message (its number is below its conversation's boundary).</summary>
    private ValueTask<bool> IsHiddenAsync(MessageHead head, CancellationToken cancellationToken) =>
        boundaries.HidesAsync(head.ConversationId, head.Seq, cancellationToken);

    /// <summary>
    /// Locks the conversation of the message for a change under a check (reactions, pins) and reads its access again. For a reply the thread's
    /// row first, then the parent's (the order every thread change keeps), so an archive or a removal of the parent that runs at the same time
    /// is serialized with the change; the answer is then the parent's access, which is the thread's.
    /// </summary>
    private async Task<ConversationAccess?> LockTargetAsync(Guid organizationId, MessageHead head, Guid accountId, CancellationToken cancellationToken)
    {
        var locked = await conversations.LockForChangeAsync(organizationId, head.ConversationId, accountId, cancellationToken);
        return locked is { CanRead: true } && head.ThreadParentId is { } parent
            ? await conversations.LockForChangeAsync(organizationId, parent, accountId, cancellationToken)
            : locked;
    }

    /// <summary>Where a change of the message is announced: a reply's to its thread's parent with the thread id, any other to its own conversation.</summary>
    private static (Guid ConversationId, Guid? ThreadId) LiveTarget(MessageHead head) =>
        head.ThreadParentId is { } parent ? (parent, head.ConversationId) : (head.ConversationId, null);

    /// <summary>
    /// A change of a reply that was also sent to the channel changes its reference row too: the parent's next change number (its row lock,
    /// taken after the thread's) becomes the row's version. Returns the row and the number, or <see langword="null"/> when there is no row.
    /// </summary>
    private async Task<(Guid ConversationId, Guid RowId, long ChangeSeq)?> TouchBroadcastAsync(Guid organizationId, MessageHead head, CancellationToken cancellationToken)
    {
        if (head.BroadcastRowId is not { } row || head.ThreadParentId is not { } parent)
        {
            return null;
        }

        var change = await conversations.TouchAsync(organizationId, parent, cancellationToken);
        await messages.SetVersionAsync(row, change.ChangeSeq, cancellationToken);
        return (parent, row, change.ChangeSeq);
    }

    // Ids only: never the text.
    [LoggerMessage(EventId = 6, Level = LogLevel.Debug, Message = "Reply {MessageId} posted in thread {ThreadId} of conversation {ConversationId} of organization {OrganizationId} by account {AccountId}.")]
    private static partial void LogReplied(ILogger logger, Guid messageId, Guid threadId, Guid conversationId, Guid organizationId, Guid accountId);
}
