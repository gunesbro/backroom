using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Permissions.Contracts;

namespace Backroom.Modules.Files.Application.Access;

/// <summary>
/// Who may upload to a conversation, who may download a file and who may delete one (docs/contracts/phase-2.md, flow 6, steps 1, 5 and 6), asked anew
/// on every request. The endpoint has checked the organization membership.
/// </summary>
internal sealed class FileAccessCheck(IConversationReadAccess conversations, IMessageFileAccess messages, IOrganizationPermissionCheck permissions)
{
    /// <summary>
    /// Whether the account may post in the conversation, as Messaging decides it: an open member of a conversation
    /// that is not archived (an archived conversation is readable, so its files still download, but takes no upload).
    /// </summary>
    public Task<bool> CanPostAsync(Guid organizationId, Guid conversationId, Guid accountId, CancellationToken cancellationToken) =>
        conversations.CanPostAsync(organizationId, conversationId, accountId, cancellationToken);

    /// <summary>
    /// A ready upload that no message carries yet: only its uploader, and only while they can still read its
    /// conversation. An attached file: whoever can read a message that carries it (Messaging decides).
    /// Every other state (pending, scanning, rejected, deleted, expired) is refused.
    /// </summary>
    public async Task<bool> CanDownloadAsync(Guid organizationId, FileRecord file, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Status switch
        {
            FileStatus.Ready => file.UploaderAccountId == accountId
                && await conversations.CanReadAsync(organizationId, file.ConversationId, accountId, cancellationToken),
            FileStatus.Attached => await messages.CanReadFileAsync(organizationId, file.Id, accountId, cancellationToken),
            _ => false,
        };
    }

    /// <summary>
    /// Who may delete a file that is not yet deleted: its uploader while they can still read its conversation; anyone else only
    /// for an attached file, with <c>files.remove-others-public</c>, in a public channel (a file nobody else can see is not theirs
    /// to remove). Every refusal looks the same to the caller.
    /// </summary>
    public async Task<bool> CanDeleteAsync(Guid organizationId, FileRecord file, Guid accountId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.UploaderAccountId == accountId)
        {
            return await conversations.CanReadAsync(organizationId, file.ConversationId, accountId, cancellationToken);
        }

        return file.Status == FileStatus.Attached
            && await conversations.IsPublicChannelAsync(organizationId, file.ConversationId, accountId, cancellationToken)
            && await permissions.HasPermissionAsync(accountId, SystemRoles.FilesRemoveOthersPublic, cancellationToken);
    }
}
