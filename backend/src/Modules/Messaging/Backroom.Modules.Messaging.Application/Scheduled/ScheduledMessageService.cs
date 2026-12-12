using System.Text.Json;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// A person's scheduled messages (docs/contracts/phase-2.md, "Server details (step 18, scheduled messages and off-hours)"). Everything here is personal: every statement
/// names the caller's account, never one taken from a request, nothing lists another person's rows, and an unknown draft and someone else's answer the same
/// (<c>404 messaging.scheduled_not_found</c>); Owner and Admin have no route to them. Behind <c>Features:ScheduledMessages</c>. Content is never logged: logs carry ids.
/// </summary>
internal sealed partial class ScheduledMessageService(
    IScheduledStore store,
    IConversationStore conversations,
    IMessageStore messages,
    ScheduledMessageSender sender,
    AfterCommitLiveEvents liveEvents,
    IOrganizationContext context,
    IIdGenerator ids,
    ScheduledMessagesFeature feature,
    RichText richText,
    MessageReply messageReply,
    ThreadsFeature threads,
    TimeProvider timeProvider,
    Backroom.Modules.Messaging.Application.History.HistoryBoundaries boundaries,
    ILogger<ScheduledMessageService> logger)
{
    public static readonly Error Unavailable =
        Error.NotFound("messaging.scheduled_messages_unavailable", "Scheduled messages are not available yet.");

    public static readonly Error NotFound =
        Error.NotFound("messaging.scheduled_not_found", "There is no such scheduled message.");

    public static readonly Error Limit =
        Error.Conflict("messaging.scheduled_limit", "A person can have at most 100 pending scheduled messages.");

    /// <summary>The content and addressing of a new scheduled message (<c>POST /scheduled-messages</c>).</summary>
    public sealed record CreateRequest(
        Guid? ConversationId, Guid? ThreadRootMessageId, Guid? ReplyToMessageId, bool? AlsoSendToChannel, string? Text, JsonElement? Blocks, string? SendAt, IReadOnlyList<Guid>? Attachments = null);

    /// <summary>A change (<c>PATCH /scheduled-messages/{id}</c>): the body (text or blocks) and/or the time; absent fields stay.</summary>
    public sealed record PatchRequest(string? Text, JsonElement? Blocks, string? SendAt, IReadOnlyList<Guid>? Attachments = null);

    /// <summary>Files on a scheduled message wait for the owner's decision (docs/contracts/phase-2.md, "Server details (step 22)"): they are refused, not dropped.</summary>
    public static readonly Error AttachmentsUnsupported =
        Error.Validation("messaging.scheduled_attachments_unsupported", "A scheduled message cannot carry files yet; send the files in a message now.");

    public async Task<Result<ScheduledEntry>> CreateAsync(Guid accountId, CreateRequest request, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        ArgumentNullException.ThrowIfNull(request);
        if (request.Attachments is { Count: > 0 })
        {
            return AttachmentsUnsupported;
        }

        if (request.ConversationId is not { } conversationId || conversationId == Guid.Empty)
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("conversation");
        }

        // Everything that needs no data first: the body follows the rules of a send, the time the rules of this feature.
        var (content, refusal) = ParseContent(request.Text, request.Blocks);
        if (refusal is not null)
        {
            return refusal;
        }

        if (request.ReplyToMessageId == Guid.Empty || request.ThreadRootMessageId == Guid.Empty)
        {
            return ScheduledParsing.ScheduledInvalid.WithReason(request.ThreadRootMessageId == Guid.Empty ? "thread_root" : "reply.id");
        }

        if (request.ThreadRootMessageId is not null && request.ReplyToMessageId is not null)
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("reply.thread");
        }

        if (request.AlsoSendToChannel == true && request.ThreadRootMessageId is null)
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("also_send_to_channel");
        }

        if (request.ReplyToMessageId is not null && !messageReply.Enabled)
        {
            return MessageService.ReplyUnavailable;
        }

        if (request.ThreadRootMessageId is not null && !threads.Enabled)
        {
            return ThreadService.ThreadsUnavailable;
        }

        if (!ScheduledParsing.TryTime(request.SendAt, out var sendAt))
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("send_at");
        }

        var now = StoredTime.Now(timeProvider);
        if (!ScheduledParsing.InRange(sendAt, now))
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("send_at.range");
        }

        // What a send checks now, in the order a send checks it, so an obvious failure answers at once (the job checks it all again when the time comes).
        var organizationId = OrganizationId;
        var access = await conversations.FindAsync(organizationId, conversationId, accountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return MessageService.ConversationNotFound;
        }

        if (access.IsThread)
        {
            return MessageService.ThreadInvalid.WithReason("conversation.thread");
        }

        if (access.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!access.IsMember)
        {
            return MessageService.NotMember;
        }

        if (request.ThreadRootMessageId is { } rootId && await CheckRootAsync(conversationId, rootId, cancellationToken) is { } rootRefusal)
        {
            return rootRefusal;
        }

        if (request.ReplyToMessageId is { } quoteId && await CheckQuoteAsync(conversationId, quoteId, cancellationToken) is { } quoteRefusal)
        {
            return quoteRefusal;
        }

        var row = new NewScheduledMessage(
            ids.NewId(), organizationId, accountId, conversationId, request.ThreadRootMessageId, request.ReplyToMessageId,
            request.AlsoSendToChannel == true, content.Text, content.BlocksJson, sendAt, now);
        await store.LockPersonAsync(organizationId, accountId, cancellationToken);
        if (!await store.AddAsync(row, ScheduledMessagesFeature.MaxPending, ScheduledMessagesFeature.MaxDrafts, cancellationToken))
        {
            return Limit;
        }

        liveEvents.Add(new ScheduledChangedPayload(organizationId, accountId, row.Id));
        LogChanged(logger, organizationId, accountId, row.Id, "created");
        return new ScheduledEntry(
            row.Id, accountId, conversationId, row.ThreadRootMessageId, row.ReplyToMessageId, row.AlsoSendToChannel, row.Text, row.BlocksJson, sendAt,
            ScheduledStatus.Pending, null, null, now, now);
    }

    public async Task<Result<ScheduledPage>> ListAsync(Guid accountId, string? after, int? limit, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var pageSize = limit ?? ScheduledParsing.DefaultPageSize;
        if (pageSize is < 1 or > ScheduledParsing.MaxPageSize)
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("limit");
        }

        if (!ScheduledParsing.TryCursor(after, out var afterSendAt, out var afterId))
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("after");
        }

        // One more than asked for tells whether another page follows.
        var found = await store.ListAsync(OrganizationId, accountId, afterSendAt, afterId, pageSize + 1, cancellationToken);
        var page = found.Count > pageSize ? [.. found.Take(pageSize)] : found;
        return new ScheduledPage(page, found.Count > pageSize ? ScheduledParsing.Cursor(page[^1]) : null);
    }

    public async Task<Result<ScheduledEntry>> GetAsync(Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        return await store.GetAsync(OrganizationId, accountId, id, forUpdate: false, cancellationToken) is { } entry ? entry : NotFound;
    }

    public async Task<Result<ScheduledEntry>> UpdateAsync(Guid accountId, Guid id, PatchRequest request, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        ArgumentNullException.ThrowIfNull(request);
        if (request.Attachments is { Count: > 0 })
        {
            return AttachmentsUnsupported;
        }

        var hasBody = request.Text is not null || request.Blocks is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
        if (!hasBody && request.SendAt is null)
        {
            return ScheduledParsing.ScheduledInvalid.WithReason("body");
        }

        var (content, refusal) = hasBody ? ParseContent(request.Text, request.Blocks) : (new Content(null, null), null);
        if (refusal is not null)
        {
            return refusal;
        }

        var now = StoredTime.Now(timeProvider);
        DateTimeOffset sendAt = default;
        if (request.SendAt is not null)
        {
            if (!ScheduledParsing.TryTime(request.SendAt, out sendAt))
            {
                return ScheduledParsing.ScheduledInvalid.WithReason("send_at");
            }

            if (!ScheduledParsing.InRange(sendAt, now))
            {
                return ScheduledParsing.ScheduledInvalid.WithReason("send_at.range");
            }
        }

        var organizationId = OrganizationId;

        // The row lock first: the dispatch consumer takes it too, so a draft is either changed before it is sent or gone when this runs.
        if (await store.GetAsync(organizationId, accountId, id, forUpdate: true, cancellationToken) is not { } current)
        {
            return NotFound;
        }

        // A failed draft that gets a new time is pending again and counts against the limit.
        if (request.SendAt is not null && current.Status == ScheduledStatus.Failed)
        {
            await store.LockPersonAsync(organizationId, accountId, cancellationToken);
            if (await store.CountPendingAsync(organizationId, accountId, ScheduledMessagesFeature.MaxPending, cancellationToken) >= ScheduledMessagesFeature.MaxPending)
            {
                return Limit;
            }
        }

        var patch = new ScheduledPatch(hasBody, content.Text, content.BlocksJson, request.SendAt is not null, sendAt);
        if (await store.UpdateAsync(organizationId, accountId, id, patch, now, cancellationToken) is not { } updated)
        {
            return NotFound;
        }

        liveEvents.Add(new ScheduledChangedPayload(organizationId, accountId, id));
        LogChanged(logger, organizationId, accountId, id, "updated");
        return updated;
    }

    public async Task<Result> DeleteAsync(Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var organizationId = OrganizationId;
        if (!await store.DeleteOwnAsync(organizationId, accountId, id, cancellationToken))
        {
            return NotFound;
        }

        liveEvents.Add(new ScheduledChangedPayload(organizationId, accountId, id));
        LogChanged(logger, organizationId, accountId, id, "deleted");
        return Result.Success;
    }

    /// <summary>
    /// <c>POST /scheduled-messages/{id}/send-now</c>: the draft (pending, or failed to retry it) is sent at once through the regular send path, in this request,
    /// so a refusal (the conversation was archived, the author left) answers the way a send would and the draft stays untouched. On success the draft is gone.
    /// </summary>
    public async Task<Result<ScheduledSent>> SendNowAsync(Guid accountId, Guid id, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var organizationId = OrganizationId;
        if (await store.GetAsync(organizationId, accountId, id, forUpdate: true, cancellationToken) is not { } row)
        {
            return NotFound;
        }

        var sent = await sender.SendAsync(row, cancellationToken);
        if (!sent.IsSuccess)
        {
            return sent.Error;
        }

        await store.DeleteAsync(organizationId, id, cancellationToken);
        liveEvents.Add(new ScheduledChangedPayload(organizationId, accountId, id));
        LogChanged(logger, organizationId, accountId, id, "sent");
        return sent;
    }

    private sealed record Content(string? Text, string? BlocksJson);

    // The body of a send: blocks (a closed schema, nothing dropped silently) or plain text; stored as the canonical blocks or the prepared text.
    private (Content Content, Error? Refusal) ParseContent(string? text, JsonElement? blocks)
    {
        if (blocks is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } received)
        {
            if (!richText.Enabled)
            {
                return (new Content(null, null), MessageService.MessageInvalid.WithReason("blocks.disabled"));
            }

            return MessageBlocks.Parse(received, out var parsed) is { } refused
                ? (new Content(null, null), refused)
                : (new Content(null, MessageBlocks.ToJson(parsed!.Blocks)), null);
        }

        return MessageText.TryPrepare(text, out var prepared)
            ? (new Content(prepared, null), null)
            : (new Content(null, null), MessageService.MessageInvalid.WithReason("text"));
    }

    private async Task<Error?> CheckRootAsync(Guid conversationId, Guid rootId, CancellationToken cancellationToken)
    {
        if (await messages.FindHeadAsync(rootId, cancellationToken) is not { } root || root.ConversationId != conversationId
            || await boundaries.HidesAsync(conversationId, root.Seq, cancellationToken))
        {
            return MessageService.MessageNotFound;
        }

        if (!string.Equals(root.Kind, MessageKinds.Text, StringComparison.Ordinal))
        {
            return MessageService.ThreadInvalid.WithReason("root.kind");
        }

        return root.ThreadId is null && root.Deleted ? MessageService.ThreadInvalid.WithReason("root.deleted") : null;
    }

    private async Task<Error?> CheckQuoteAsync(Guid conversationId, Guid quoteId, CancellationToken cancellationToken)
    {
        var source = await messages.FindQuoteSourceAsync(quoteId, cancellationToken);
        if (source is null || source.ConversationId != conversationId || await boundaries.HidesAsync(conversationId, source.Seq, cancellationToken))
        {
            return MessageService.ReplyInvalid.WithReason("reply.not_found");
        }

        return source.Deleted ? MessageService.ReplyInvalid.WithReason("reply.deleted") : null;
    }

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids only: never the content.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Scheduled message {ScheduledId} of account {AccountId} in organization {OrganizationId} {Change}.")]
    private static partial void LogChanged(ILogger logger, Guid organizationId, Guid accountId, Guid scheduledId, string change);
}
