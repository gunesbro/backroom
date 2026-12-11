using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Channels;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>
/// Forwarding a message (docs/contracts/phase-2.md, "Server details (step 16)"; HTTP <c>POST .../messages/{id}/forward</c>). A copy is a message of its own
/// in each target whose content is the original's, read from the original at read time (it stores only its note), so an edit and the delete of the
/// original show in every copy. Checks run in this order: the body, the flag, read access to the original (one answer for an unknown, an unreadable
/// and a deleted message, Owner and Admin included), its kind, the note, the confirmed epoch, then the targets.
/// <para>
/// One transaction, all or nothing. <b>Lock order:</b> first the transaction-level advisory lock of the original (only this path takes it, so the cap of
/// live copies is counted exactly), then the target conversation rows in ascending order of their ids (<see cref="ForwardIds.LockOrder"/>, the order of
/// the worker's refresh too); each copy takes the next <c>seq</c>, <c>version_seq</c> and <c>change_seq</c> of its conversation. A retried call is
/// answered from the copies the first call stored (their client message ids are derived from the request id, the original and the target).
/// </para>
/// </summary>
internal sealed partial class ForwardService(
    IMessageStore messages,
    IChannelStore channels,
    IConversationStore conversations,
    DirectMessageService directMessages,
    IOutbox outbox,
    AfterCommitLiveEvents liveEvents,
    IIdGenerator ids,
    IOrganizationContext context,
    ICellEpoch cellEpoch,
    RichText richText,
    ForwardingFeature feature,
    ReadStateService readStateService,
    FeedPending feedPending,
    IMemberNames memberNames,
    TimeProvider timeProvider,
    Backroom.Modules.Messaging.Application.History.HistoryBoundaries boundaries,
    Attachments.MessageAttachments attachmentLoader,
    ILogger<ForwardService> logger)
{
    private static readonly Dictionary<Guid, string> s_noNames = [];

    public static readonly Error Unavailable =
        Error.NotFound("messaging.forward_unavailable", "Forwarding messages is not available yet.");

    public static readonly Error Invalid =
        Error.Validation("messaging.forward_invalid", "Name 1 to 10 targets, each a conversation or the accounts of a direct message, and a request id; the reason names what was refused.");

    public static readonly Error LimitReached =
        Error.Conflict("messaging.forward_limit", "A message has at most 100 live copies.");

    public async Task<ForwardResult> ForwardAsync(
        Guid accountId, Guid messageId, IReadOnlyList<ForwardTargetInput?>? targets, JsonElement? note, Guid? clientRequestId, CancellationToken cancellationToken)
    {
        // The body, before any data is read.
        if (!TryReadTargets(targets, out var requested, out var targetsReason))
        {
            return ForwardResult.Refuse(Invalid.WithReason(targetsReason));
        }

        if (clientRequestId is not { } requestId || requestId == Guid.Empty)
        {
            return ForwardResult.Refuse(Invalid.WithReason("client_request_id"));
        }

        ParsedBlocks? parsedNote = null;
        if (note is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } received)
        {
            if (!richText.Enabled)
            {
                return ForwardResult.Refuse(MessageService.MessageInvalid.WithReason("blocks.disabled"));
            }

            if (MessageBlocks.Parse(received, out parsedNote) is { } refused)
            {
                return ForwardResult.Refuse(refused);
            }
        }

        if (!feature.Enabled)
        {
            return ForwardResult.Refuse(Unavailable);
        }

        // The original: a thread_broadcast row stands for its reply, a copy for its original (which the forwarder must be able to read too).
        var organizationId = OrganizationId;
        var (originalRefusal, original) = await ResolveOriginalAsync(organizationId, accountId, messageId, cancellationToken);
        if (originalRefusal is not null)
        {
            return ForwardResult.Refuse(originalRefusal);
        }

        var originalId = original!.Id;
        var (noteRefusal, noteText, noteJson, mentioned) = await ResolveNoteAsync(parsedNote, cancellationToken);
        if (noteRefusal is not null)
        {
            return ForwardResult.Refuse(noteRefusal);
        }

        if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } confirmed)
        {
            return ForwardResult.Refuse(MessageService.EpochUnconfirmed);
        }

        var epoch = confirmed.ToString(CultureInfo.InvariantCulture);

        // The advisory lock of the original, then the original again: a delete or a removal that committed while this waited is visible now.
        await messages.LockOriginalAsync(originalId, cancellationToken);
        (originalRefusal, _) = await ResolveOriginalAsync(organizationId, accountId, originalId, cancellationToken);
        if (originalRefusal is not null)
        {
            return ForwardResult.Refuse(originalRefusal);
        }

        // The targets; a DM or group DM is opened (or reused) like POST /dms, in this transaction, so a refusal below leaves none behind. Conversations
        // first, then the DMs in the order of their pair keys, so two forwards that create the same DMs never wait for each other in opposite orders.
        var resolvedByIndex = new Dictionary<int, Guid>(requested.Count);
        foreach (var (index, target) in requested.Where(entry => entry.Target.ConversationId is not null))
        {
            // The same answer for an unknown conversation, one the forwarder cannot read and one they cannot post to (a thread is never a target).
            var id = target.ConversationId!.Value;
            if (await conversations.FindAsync(organizationId, id, accountId, cancellationToken) is not { CanPost: true, IsThread: false })
            {
                return ForwardResult.Refuse(MessageService.ConversationNotFound, index);
            }

            resolvedByIndex[index] = id;
        }

        foreach (var (index, target) in requested.Where(entry => entry.Target.ConversationId is null).OrderBy(entry => PairKeyOf(accountId, entry.Target.AccountIds!), StringComparer.Ordinal))
        {
            var opened = await directMessages.OpenAsync(accountId, target.AccountIds, cancellationToken);
            if (!opened.IsSuccess)
            {
                return ForwardResult.Refuse(opened.Error, index);
            }

            resolvedByIndex[index] = opened.GetValueOrThrow().Entry.Id;
        }

        var resolved = new List<(int Index, Guid ConversationId)>(requested.Count);
        var seen = new HashSet<Guid>();
        foreach (var (index, _) in requested)
        {
            if (seen.Add(resolvedByIndex[index]))
            {
                resolved.Add((index, resolvedByIndex[index]));
            }
        }

        // A retry: the copies the first call stored come back as they are.
        var clientIds = resolved.ToDictionary(target => target.ConversationId, target => ForwardIds.ClientMessageId(requestId, originalId, target.ConversationId));
        var existing = (await messages.FindCopiesAsync(accountId, originalId, [.. clientIds.Keys], [.. clientIds.Values], cancellationToken))
            .ToDictionary(copy => copy.ConversationId);
        var fresh = resolved.Where(target => !existing.ContainsKey(target.ConversationId)).ToList();
        if (fresh.Count == 0)
        {
            return ForwardResult.Of(new ForwardOutcome([.. resolved.Select(target => existing[target.ConversationId])], Created: false, epoch));
        }

        var live = await messages.CountLiveCopiesAsync(organizationId, originalId, cancellationToken);
        if (live + fresh.Count > ForwardingFeature.MaxCopiesPerOriginal)
        {
            return ForwardResult.Refuse(LimitReached, remaining: Math.Max(0, ForwardingFeature.MaxCopiesPerOriginal - live));
        }

        var origin = FirstOrNull(await messages.ListForwardOriginsAsync([originalId], accountId, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken));
        var originalFiles = origin is { Deleted: false, Hidden: false } ? Attachments.MessageAttachments.ToLive(await attachmentLoader.OfAsync(originalId, cancellationToken)) : null;
        var liveForward = ForwardLive.Of(ForwardView.ForLive(origin), originalFiles);
        var liveNote = noteJson is null ? null : StoredBlocks.ToLive(noteJson);
        var now = StoredTime.Now(timeProvider);
        var written = new Dictionary<Guid, ForwardedCopyRef>(fresh.Count);
        foreach (var (index, conversationId) in fresh.OrderBy(target => target.ConversationId, ForwardIds.LockOrder))
        {
            // The row lock, then the right to post again: an archive or a removal that committed meanwhile is visible now.
            if (await conversations.LockForChangeAsync(organizationId, conversationId, accountId, cancellationToken) is not { CanPost: true, IsThread: false } locked
                || await channels.NextSequenceAsync(organizationId, conversationId, now, cancellationToken) is not { } seq)
            {
                return ForwardResult.Refuse(MessageService.ConversationNotFound, index);
            }

            var copy = new NewForward(ids.NewId(), organizationId, conversationId, seq, accountId, clientIds[conversationId], noteText, noteJson, now, originalId);
            if (!await messages.AddForwardAsync(copy, cancellationToken))
            {
                // A concurrent repeat of this very call committed first (its advisory lock was released): its copy stays, and the number taken here is a gap.
                await channels.RestoreLastMessageAsync(organizationId, conversationId, cancellationToken);
                written[conversationId] = (await messages.FindCopiesAsync(accountId, originalId, [conversationId], [clientIds[conversationId]], cancellationToken)).Single();
                continue;
            }

            // Mentions of the note are the copy's own; only those who can read the target get a row. The original's mentions never notify again.
            IReadOnlyList<Guid> readers = mentioned.Count == 0
                ? []
                : await conversations.FilterReadersAsync(organizationId, conversationId, mentioned, cancellationToken);
            if (readers.Count > 0)
            {
                await messages.AddMentionsAsync(organizationId, conversationId, copy.Id, readers, cancellationToken);
            }

            if (parsedNote is { Links.Count: > 0 })
            {
                await messages.AddLinksAsync(organizationId, conversationId, copy.Id, parsedNote.Links, now, cancellationToken);
            }

            // Like a send: the forwarder's own read state moves, the feed writer gets its marker, the outbox the event, the group the live message.
            await readStateService.AdvanceOnSendAsync(organizationId, accountId, conversationId, seq, cancellationToken);
            var postedEventId = ids.NewId();
            if (feedPending.Enabled && (readers.Count > 0 || locked.Kind is ConversationKinds.Dm or ConversationKinds.GroupDm))
            {
                await feedPending.RecordAsync(organizationId, postedEventId, now, cancellationToken);
            }

            await outbox.AddAsync(new MessagePosted(postedEventId, organizationId, now, conversationId, copy.Id, accountId, now, locked.Kind, seq), cancellationToken);
            liveEvents.Add(new MessagePostedV2Payload(
                organizationId,
                conversationId,
                new LiveMessageV2(copy.Id, seq, seq, MessageKinds.Text, copy.ClientMessageId, accountId, [], noteText ?? string.Empty, now, Forward: liveForward, NoteBlocks: liveNote),
                seq,
                epoch));
            written[conversationId] = new ForwardedCopyRef(conversationId, copy.Id, seq);
        }

        LogForwarded(logger, originalId, written.Count, organizationId, accountId);
        return ForwardResult.Of(new ForwardOutcome(
            [.. resolved.Select(target => written.TryGetValue(target.ConversationId, out var made) ? made : existing[target.ConversationId])],
            Created: written.Count > 0,
            epoch));
    }

    /// <summary>
    /// The targets with their index in the request, duplicates removed (the first of equal ones stays): one conversation id each, or the accounts of a
    /// DM. Refused with the reason <c>targets</c> (none, too many, more than <see cref="ForwardingFeature.MaxTargets"/> after duplicates are removed) or
    /// <c>target_form</c> (a target that is not exactly one of the two forms).
    /// </summary>
    private static bool TryReadTargets(IReadOnlyList<ForwardTargetInput?>? targets, out List<(int Index, ForwardTargetInput Target)> distinct, out string reason)
    {
        distinct = [];
        reason = "targets";
        if (targets is not { Count: > 0 and <= ForwardingFeature.MaxRequestedTargets })
        {
            return false;
        }

        if (!TargetsWellFormed(targets))
        {
            reason = "target_form";
            return false;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < targets.Count; index++)
        {
            var target = targets[index]!;
            var key = target.ConversationId is { } id
                ? "c:" + id.ToString("N", CultureInfo.InvariantCulture)
                : "a:" + string.Join(',', target.AccountIds!.Distinct().Order().Select(account => account.ToString("N", CultureInfo.InvariantCulture)));
            if (keys.Add(key))
            {
                distinct.Add((index, target));
            }
        }

        return distinct.Count <= ForwardingFeature.MaxTargets;
    }

    // The key the DM of these accounts is found by (the same as DirectMessageService), to open several in one order.
    private static string PairKeyOf(Guid accountId, IReadOnlyList<Guid> others)
    {
        var distinct = others.Distinct().ToArray();
        return PairKey.Of(distinct.Length == 1 ? ConversationKinds.Dm : ConversationKinds.GroupDm, [.. distinct, accountId]);
    }

    // Exactly one form: a conversation id, or a list of 1 to 100 account ids (the rules of the DM itself, who may be named, are checked when it is opened).
    private static bool TargetsWellFormed(IReadOnlyList<ForwardTargetInput?> targets) => targets.All(target =>
        target is not null
        && ((target.ConversationId is { } id && id != Guid.Empty && target.AccountIds is null)
            || (target.ConversationId is null && target.AccountIds is { Count: > 0 and <= DirectMessageService.MaxRequestedAccounts } accounts && !accounts.Contains(Guid.Empty))));

    /// <summary>
    /// The message that is forwarded: the reply of a reference row, the original of a copy. One answer (<c>404 messaging.message_not_found</c>) for an
    /// unknown message, one the forwarder cannot read (also of a copy: its original needs the same), a deleted one; then its kind.
    /// </summary>
    private async Task<(Error? Refusal, MessageHead? Original)> ResolveOriginalAsync(Guid organizationId, Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        var head = await messages.FindHeadAsync(messageId, cancellationToken);
        if (head?.BroadcastOf is { } reply)
        {
            head = await messages.FindHeadAsync(reply, cancellationToken);
        }

        // A message the plan hides, or a copy whose original it hides, answers like an unknown one (docs/contracts/phase-2.md, flow 12).
        if (head is null || head.Deleted || await conversations.FindAsync(organizationId, head.ConversationId, accountId, cancellationToken) is not { CanRead: true }
            || await boundaries.HidesAsync(head.ConversationId, head.Seq, cancellationToken))
        {
            return (MessageService.MessageNotFound, null);
        }

        if (head.ForwardOfMessageId is { } originalId)
        {
            head = await messages.FindHeadAsync(originalId, cancellationToken);
            if (head is null || head.Deleted || await conversations.FindAsync(organizationId, head.ConversationId, accountId, cancellationToken) is not { CanRead: true }
                || await boundaries.HidesAsync(head.ConversationId, head.Seq, cancellationToken))
            {
                return (MessageService.MessageNotFound, null);
            }
        }

        // A poll (and, with later steps, anything that is not a text message) is not forwarded; meeting chat does not exist yet.
        return string.Equals(head.Kind, MessageKinds.Text, StringComparison.Ordinal)
            ? (null, head)
            : (Invalid.WithReason("kind"), null);
    }

    /// <summary>The note's derived text (at most 1,000 characters), its canonical JSON and the accounts it mentions, who must be active members.</summary>
    private async Task<(Error? Refusal, string? Text, string? Json, IReadOnlyList<Guid> Mentioned)> ResolveNoteAsync(ParsedBlocks? parsed, CancellationToken cancellationToken)
    {
        if (parsed is null)
        {
            return (null, null, null, []);
        }

        IReadOnlyDictionary<Guid, string> names = s_noNames;
        if (parsed.MentionedAccountIds.Count > 0)
        {
            names = await memberNames.FindActiveAsync(parsed.MentionedAccountIds, cancellationToken);
            if (names.Count != parsed.MentionedAccountIds.Count)
            {
                return (MessageBlocks.MentionInvalid, null, null, []);
            }
        }

        var derived = MessageBlocks.DeriveText(parsed, names);
        if (!MessageText.TryPrepare(derived, out var prepared))
        {
            return (MessageService.MessageInvalid.WithReason(string.IsNullOrWhiteSpace(derived) ? "text.empty" : "text.length"), null, null, []);
        }

        return prepared.Length > ForwardingFeature.MaxNoteLength
            ? (MessageService.MessageInvalid.WithReason("note.length"), null, null, [])
            : (null, prepared, MessageBlocks.ToJson(parsed.Blocks), parsed.MentionedAccountIds);
    }

    private static ForwardOrigin? FirstOrNull(IReadOnlyList<ForwardOrigin> origins) => origins.Count > 0 ? origins[0] : null;

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids and counts only: never the note.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Message {MessageId} forwarded to {Copies} conversations of organization {OrganizationId} by account {AccountId}.")]
    private static partial void LogForwarded(ILogger logger, Guid messageId, int copies, Guid organizationId, Guid accountId);
}
