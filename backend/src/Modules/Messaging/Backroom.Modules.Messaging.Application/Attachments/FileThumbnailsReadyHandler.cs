using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Application.Attachments;

/// <summary>
/// <c>files.thumbnails-ready.v1</c> → the clients of the message that carries the file learn that its thumbnail exists (docs/contracts/phase-2.md, "Server details (step 25,
/// thumbnails)"). The message's list is read now and must say <c>hasThumbnail: true</c> for the file; then <see cref="AttachmentChangeAnnouncer"/> gives the message its next change
/// number and sends <c>MessageEdited</c> with the whole list (no edited marker, the edit time does not move, the message's own group only, the plan boundary and forwarded copies as for a
/// file delete). A message that is deleted, a file no message carries (or that is deleted) and a list that does not show the thumbnail do nothing. The job writes the event only when it
/// inserts the rows, so a second event for the same file does not exist; a redelivery of one event is dropped by the inbox. Ids only in the logs.
/// </summary>
internal sealed partial class FileThumbnailsReadyHandler(
    IMessageStore messages,
    MessageAttachments attachments,
    AttachmentChangeAnnouncer announcer,
    ILogger<FileThumbnailsReadyHandler> logger) : IIntegrationEventHandler<FileThumbnailsReady>
{
    public async Task HandleAsync(FileThumbnailsReady integrationEvent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);
        if (!attachments.Enabled)
        {
            return;
        }

        var organizationId = integrationEvent.OrgId;
        if (await messages.FindAttachmentMessageAsync(organizationId, integrationEvent.FileId, cancellationToken) is not { } messageId
            || await messages.FindHeadAsync(messageId, cancellationToken) is not { Deleted: false } head)
        {
            return;
        }

        // Only a filter (no lock is held yet): the list that is sent is read by the announcer after the conversation's lock.
        var files = await attachments.OfAsync(messageId, cancellationToken);
        if (!files.Any(file => file.FileId == integrationEvent.FileId && file.HasThumbnail))
        {
            return;
        }

        await announcer.AnnounceAsync(organizationId, head, cancellationToken);
        LogAnnounced(logger, integrationEvent.FileId, messageId, organizationId);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "The thumbnail of file {FileId} was announced for message {MessageId} of organization {OrganizationId}.")]
    private static partial void LogAnnounced(ILogger logger, Guid fileId, Guid messageId, Guid organizationId);
}
