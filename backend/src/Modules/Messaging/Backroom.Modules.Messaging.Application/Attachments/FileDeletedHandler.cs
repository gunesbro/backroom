using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Application.Attachments;

/// <summary>
/// <c>files.file-deleted.v1</c> → the message that carried the file no longer shows it (docs/contracts/phase-2.md, "Server details (step 22)"). Files has
/// marked the file deleted already, so reads left it out from that moment; this consumer removes the attachment row and lets <see cref="AttachmentChangeAnnouncer"/> give the
/// message its next change number and send <c>MessageEdited</c> with the remaining files (forwarded copies follow). A repeat finds no row and does nothing, so a redelivery is
/// harmless; the event of a file no message carried does nothing at all. Ids only in the logs.
/// </summary>
internal sealed partial class FileDeletedHandler(
    IMessageStore messages,
    MessageAttachments attachments,
    AttachmentChangeAnnouncer announcer,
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

        await announcer.AnnounceAsync(organizationId, head, await attachments.OfAsync(messageId, cancellationToken), cancellationToken);
        LogRemoved(logger, integrationEvent.FileId, messageId, organizationId);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "File {FileId} was removed from message {MessageId} of organization {OrganizationId}.")]
    private static partial void LogRemoved(ILogger logger, Guid fileId, Guid messageId, Guid organizationId);
}
