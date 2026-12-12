using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Forwarding;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Attachments;

/// <summary>
/// Tells the readers of a message that its list of files changed (a file left it, <see cref="FileDeletedHandler"/>, or a file's thumbnail appeared,
/// <see cref="FileThumbnailsReadyHandler"/>): the message gets the next change number of its conversation (so <c>changed_after</c> and sync deliver the new list), and after the
/// commit <c>MessageEdited</c> goes to the message's own group with its current content and files (<c>EditedAt</c> is the time of its last real edit, so nothing shows as edited and the
/// edit time does not move). A reply that was also sent to the channel changes its reference row too, and every forwarded copy follows its original (<see cref="ForwardedCopyRefresher"/>).
/// A message the plan hides is an unknown message to its readers: its version moves (so the change number stays honest) but no content leaves. Ids only in the logs.
/// </summary>
internal sealed partial class AttachmentChangeAnnouncer(
    IMessageStore messages,
    IConversationStore conversations,
    MessageAttachments attachments,
    History.HistoryBoundaries boundaries,
    ForwardedCopyRefresher copies,
    ICellEpoch cellEpoch,
    ILiveEventPublisher live,
    AfterCommitActions afterCommit,
    ILogger<AttachmentChangeAnnouncer> logger)
{
    /// <summary>
    /// Moves the version of the message (and of its reference row and copies) and queues the live event for after the commit. The message's list is read here, after
    /// <see cref="IConversationStore.TouchAsync"/> has taken the conversation's lock, never before: two announcements of one message are then ordered like their versions, and a list that was read
    /// earlier cannot go out under a newer version (a deleted file's name would stay on the clients).
    /// </summary>
    public async Task AnnounceAsync(Guid organizationId, MessageHead head, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(head);
        var messageId = head.Id;

        // A reply: the thread's row first (the message), the parent's second (its reference row), like every change of a reply.
        var change = await conversations.TouchAsync(organizationId, head.ConversationId, cancellationToken);
        await messages.SetVersionAsync(messageId, change.ChangeSeq, cancellationToken);
        var files = await attachments.OfAsync(messageId, cancellationToken);
        var entry = await messages.FindInConversationAsync(head.ConversationId, messageId, Guid.Empty, 0, cancellationToken);
        var liveFiles = MessageAttachments.ToLive(files);
        var epoch = await cellEpoch.ConfirmedEpochAsync(cancellationToken) is { } confirmed ? confirmed.ToString(CultureInfo.InvariantCulture) : null;
        var payloads = new List<MessageEditedPayload>();
        var hidden = await boundaries.HidesAsync(head.ConversationId, head.Seq, cancellationToken);
        if (!hidden && entry is { Blocks: not null, Text: not null } && epoch is not null)
        {
            var blocks = StoredBlocks.ToLive(entry.Blocks);
            var editedAt = entry.EditedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
            var (liveConversation, liveThread) = head.ThreadParentId is { } parent ? (parent, head.ConversationId) : (head.ConversationId, (Guid?)null);
            payloads.Add(new MessageEditedPayload(organizationId, liveConversation, messageId, change.ChangeSeq, change.ChangeSeq, blocks, entry.Text, editedAt, epoch, liveThread, Attachments: liveFiles));
        }

        if (head is { BroadcastRowId: { } rowId, ThreadParentId: { } rowParent })
        {
            var rowChange = await conversations.TouchAsync(organizationId, rowParent, cancellationToken);
            await messages.SetVersionAsync(rowId, rowChange.ChangeSeq, cancellationToken);
            liveFiles = MessageAttachments.ToLive(await attachments.OfAsync(messageId, cancellationToken)); // after this conversation's lock too
            var row = await messages.FindInConversationAsync(rowParent, rowId, Guid.Empty, 0, cancellationToken);
            if (!hidden && row is not null && !await boundaries.HidesAsync(rowParent, row.Seq, cancellationToken)
                && entry is { Blocks: not null, Text: not null } && epoch is not null)
            {
                var rowEditedAt = entry.EditedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
                payloads.Add(new MessageEditedPayload(organizationId, rowParent, rowId, rowChange.ChangeSeq, rowChange.ChangeSeq, StoredBlocks.ToLive(entry.Blocks), entry.Text, rowEditedAt, epoch, Attachments: liveFiles));
            }
        }

        await copies.RefreshAsync(organizationId, messageId, cancellationToken);
        if (payloads.Count > 0)
        {
            afterCommit.Add(token => PublishAsync(payloads, token));
        }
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

    // The exception type only: its message could carry the payload.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Announcing the change of a message's files failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogAnnounceFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId);
}
