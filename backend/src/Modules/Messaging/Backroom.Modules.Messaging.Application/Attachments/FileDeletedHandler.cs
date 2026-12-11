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
/// <c>files.file-deleted.v1</c> → the message that carried the file no longer shows it (docs/contracts/phase-2.md, "Server details (step 22)"). Files has
/// marked the file deleted already, so reads left it out from that moment; this consumer removes the attachment row, gives the message the next change number of
/// its conversation (so <c>changed_after</c> and sync deliver the new list) and, after the commit, sends <c>MessageEdited</c> with the message's current content and
/// its remaining files (<c>EditedAt</c> is the time of its last real edit). A reply that was also sent to the channel changes its reference row too, and
/// every forwarded copy follows its original (<see cref="ForwardedCopyRefresher"/>). A repeat finds no row and does nothing, so a redelivery is harmless; the
/// event of a file no message carried does nothing at all. Ids only in the logs.
/// </summary>
internal sealed partial class FileDeletedHandler(
    IMessageStore messages,
    IConversationStore conversations,
    MessageAttachments attachments,
    History.HistoryBoundaries boundaries,
    ForwardedCopyRefresher copies,
    ICellEpoch cellEpoch,
    ILiveEventPublisher live,
    AfterCommitActions afterCommit,
    ILogger<FileDeletedHandler> logger) : IIntegrationEventHandler<FileDeleted>
{
    public async Task HandleAsync(FileDeleted integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        if (!attachments.Enabled || integrationEvent.MessageId is null)
        {
            return;
        }

        var organizationId = integrationEvent.OrgId;
        if (await messages.RemoveAttachmentAsync(organizationId, integrationEvent.FileId, cancellationToken) is not { } messageId
            || await messages.FindHeadAsync(messageId, cancellationToken) is not { Deleted: false } head)
        {
            return;
        }

        // A reply: the thread's row first (the message), the parent's second (its reference row), like every change of a reply.
        var change = await conversations.TouchAsync(organizationId, head.ConversationId, cancellationToken);
        await messages.SetVersionAsync(messageId, change.ChangeSeq, cancellationToken);
        var entry = await messages.FindInConversationAsync(head.ConversationId, messageId, Guid.Empty, 0, cancellationToken);
        var files = MessageAttachments.ToLive(await attachments.OfAsync(messageId, cancellationToken));
        var epoch = await cellEpoch.ConfirmedEpochAsync(cancellationToken) is { } confirmed ? confirmed.ToString(CultureInfo.InvariantCulture) : null;
        var payloads = new List<MessageEditedPayload>();
        // A message the plan hides is an unknown message to its readers: its version moves (so the change number stays honest) but no content leaves.
        var hidden = await boundaries.HidesAsync(head.ConversationId, head.Seq, cancellationToken);
        if (!hidden && entry is { Blocks: not null, Text: not null } && epoch is not null)
        {
            var blocks = StoredBlocks.ToLive(entry.Blocks);
            var editedAt = entry.EditedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
            var (liveConversation, liveThread) = head.ThreadParentId is { } parent ? (parent, head.ConversationId) : (head.ConversationId, (Guid?)null);
            payloads.Add(new MessageEditedPayload(organizationId, liveConversation, messageId, change.ChangeSeq, change.ChangeSeq, blocks, entry.Text, editedAt, epoch, liveThread, Attachments: files));
        }

        if (head is { BroadcastRowId: { } rowId, ThreadParentId: { } rowParent })
        {
            var rowChange = await conversations.TouchAsync(organizationId, rowParent, cancellationToken);
            await messages.SetVersionAsync(rowId, rowChange.ChangeSeq, cancellationToken);
            var row = await messages.FindInConversationAsync(rowParent, rowId, Guid.Empty, 0, cancellationToken);
            if (!hidden && row is not null && !await boundaries.HidesAsync(rowParent, row.Seq, cancellationToken)
                && entry is { Blocks: not null, Text: not null } && epoch is not null)
            {
                var rowEditedAt = entry.EditedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
                payloads.Add(new MessageEditedPayload(organizationId, rowParent, rowId, rowChange.ChangeSeq, rowChange.ChangeSeq, StoredBlocks.ToLive(entry.Blocks), entry.Text, rowEditedAt, epoch, Attachments: files));
            }
        }

        await copies.RefreshAsync(organizationId, messageId, cancellationToken);
        if (payloads.Count > 0)
        {
            afterCommit.Add(token => PublishAsync(payloads, token));
        }

        LogRemoved(logger, integrationEvent.FileId, messageId, organizationId);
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

    [LoggerMessage(Level = LogLevel.Debug, Message = "File {FileId} was removed from message {MessageId} of organization {OrganizationId}.")]
    private static partial void LogRemoved(ILogger logger, Guid fileId, Guid messageId, Guid organizationId);

    // The exception type only: its message could carry the payload.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Announcing the removal of a file from a message failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogAnnounceFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId);
}
