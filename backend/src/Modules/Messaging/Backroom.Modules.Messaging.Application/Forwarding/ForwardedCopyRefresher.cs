using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Forwarding;

/// <summary>
/// Copies follow their original (docs/contracts/phase-2.md, "Server details (step 16)"): when the original is edited or deleted, each live copy takes
/// the next change number of its conversation as its <c>version_seq</c> (so <c>changed_after</c> and sync deliver it) and, after the commit, its group is
/// sent <c>MessageEdited</c> with the copy's new shape (<c>forward</c>, no per-viewer link; a deleted original shows as <c>forward.deleted</c>, the copy
/// itself stays). Runs in the consumer's unit of work: the copies are read in batches of <see cref="BatchSize"/> in the order of their conversations
/// (the order of the forward path's row locks), so it never waits for a forward in the opposite order. Ids and counts only in the logs.
/// </summary>
internal sealed partial class ForwardedCopyRefresher(
    IMessageStore messages,
    IConversationStore conversations,
    ICellEpoch cellEpoch,
    ILiveEventPublisher live,
    AfterCommitActions afterCommit,
    ForwardingFeature feature,
    Attachments.MessageAttachments attachmentLoader,
    History.HistoryBoundaries boundaries,
    TimeProvider timeProvider,
    ILogger<ForwardedCopyRefresher> logger)
{
    /// <summary>The copies one statement reads (a message has at most 100 live copies).</summary>
    public const int BatchSize = 100;

    public async Task RefreshAsync(Guid organizationId, Guid originalId, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return;
        }

        // The original's advisory lock first (then the conversation rows in ascending order, like the forward path): a forward that began before this
        // edit or delete either committed its copies before this lists them, or waits and then sees the change. The original is read after the lock.
        await messages.LockOriginalAsync(originalId, cancellationToken);
        var afterConversation = Guid.Empty;
        var afterId = Guid.Empty;
        var batch = await messages.ListLiveCopiesAsync(organizationId, originalId, afterConversation, afterId, BatchSize, cancellationToken);
        if (batch.Count == 0)
        {
            return;
        }

        // No reader: the live shape is the same for everyone, the link only for a public source. The plan boundary applies as on reads (an original the plan
        // hides cannot be edited or deleted, but a live shape never carries hidden content).
        var origin = await messages.ListForwardOriginsAsync([originalId], Guid.Empty, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken) is { Count: > 0 } origins ? origins[0] : null;
        // The original's files go with the shape, unless it is deleted or hidden (a copy never makes a hidden original's files visible).
        var files = origin is { Deleted: false, Hidden: false } ? Attachments.MessageAttachments.ToLive(await attachmentLoader.OfAsync(originalId, cancellationToken)) : null;
        var forward = ForwardLive.Of(ForwardView.ForLive(origin), files);
        var epoch = await cellEpoch.ConfirmedEpochAsync(cancellationToken) is { } confirmed ? confirmed.ToString(CultureInfo.InvariantCulture) : null;
        var at = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        var payloads = new List<MessageEditedPayload>();
        var count = 0;
        while (true)
        {
            foreach (var copy in batch)
            {
                var change = await conversations.TouchAsync(organizationId, copy.ConversationId, cancellationToken);
                await messages.SetVersionAsync(copy.Id, change.ChangeSeq, cancellationToken);
                payloads.Add(new MessageEditedPayload(
                    organizationId, copy.ConversationId, copy.Id, change.ChangeSeq, change.ChangeSeq, [], copy.NoteText ?? string.Empty, at, epoch ?? string.Empty, Forward: forward));
                count++;
            }

            if (batch.Count < BatchSize)
            {
                break;
            }

            afterConversation = batch[^1].ConversationId;
            afterId = batch[^1].Id;
            batch = await messages.ListLiveCopiesAsync(organizationId, originalId, afterConversation, afterId, BatchSize, cancellationToken);
        }

        // Without a confirmed epoch no number can be announced; clients catch up with changed_after.
        if (epoch is not null && payloads.Count > 0)
        {
            afterCommit.Add(token => PublishAsync(payloads, token));
        }

        LogRefreshed(logger, originalId, count, organizationId);
    }

    private async Task PublishAsync(List<MessageEditedPayload> payloads, CancellationToken cancellationToken)
    {
        foreach (var payload in payloads)
        {
            try
            {
                await live.PublishAsync(payload, cancellationToken);
            }
#pragma warning disable CA1031 // Best effort: the change is committed, a client that misses the live event finds it with changed_after.
            catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogAnnounceFailed(logger, exception.GetType().Name, payload.OrgId, payload.ConversationId);
            }
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "The {Copies} copies of message {MessageId} of organization {OrganizationId} were refreshed.")]
    private static partial void LogRefreshed(ILogger logger, Guid messageId, int copies, Guid organizationId);

    // The exception type only: its message could carry the payload.
    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Announcing the change of a forwarded copy failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogAnnounceFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId);
}
