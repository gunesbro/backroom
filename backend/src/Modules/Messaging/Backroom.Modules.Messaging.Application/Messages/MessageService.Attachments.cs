using System.Text.Json;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Attachments;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Attachments (docs/contracts/phase-2.md, flow 6, steps 4 and 6; "Server details (step 22)"). A send or a reply names at most <see cref="IFileAttachments.MaxPerMessage"/>
/// files; they are attached in the same transaction as the message, after its row exists and under the conversation's row lock, by one conditional statement in
/// Files (ready, unattached, uploaded by the author to this conversation or, for a thread reply, its parent). Anything else answers
/// <c>400 messaging.attachment_invalid</c> without saying which file, and the request rolls back. A message may have no text when it carries files.
/// </summary>
internal sealed partial class MessageService
{
    public static readonly Error AttachmentInvalid =
        Error.Validation("messaging.attachment_invalid", "A message names at most 10 distinct files that are ready, unattached and uploaded by its author to this conversation; the reason names what was refused.");

    public static readonly Error AttachmentsUnavailable =
        Error.Forbidden("messaging.attachments_unavailable", "Attachments are not available yet.");

    /// <summary>The requested files, or the refusal: none requested is no attachments; with the flag off a request that names files is refused.</summary>
    private Error? CheckAttachments(IReadOnlyList<Guid>? requested, out IReadOnlyList<Guid> fileIds)
    {
        fileIds = [];
        if (requested is not { Count: > 0 })
        {
            return null;
        }

        if (!attachmentsFeature.Enabled)
        {
            return AttachmentsUnavailable;
        }

        if (requested.Count > IFileAttachments.MaxPerMessage)
        {
            return AttachmentInvalid.WithReason("attachments.count");
        }

        if (requested.Any(id => id == Guid.Empty))
        {
            return AttachmentInvalid.WithReason("attachments.id");
        }

        if (requested.Distinct().Count() != requested.Count)
        {
            return AttachmentInvalid.WithReason("attachments.duplicate");
        }

        fileIds = requested;
        return null;
    }

    /// <summary>A body with neither text nor blocks (or an empty list of blocks); with attachments that is a message of files only.</summary>
    private static bool IsEmptyBody(string? text, JsonElement? blocks) =>
        string.IsNullOrWhiteSpace(text)
        && (blocks is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } || (blocks is { ValueKind: JsonValueKind.Array } list && list.GetArrayLength() == 0));

    /// <summary>
    /// Attaches the files to the message just inserted and records them in their order. <see langword="null"/> files with a refusal when Files says no. With none
    /// requested the answer is an empty list (null while the flag is off, so reads keep their earlier shape).
    /// </summary>
    private async Task<(Error? Refusal, IReadOnlyList<FileAttachment>? Files)> AttachAsync(
        Guid organizationId, Guid authorAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, DateTimeOffset sharedAt, IReadOnlyList<Guid> fileIds, CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0)
        {
            return (null, attachmentsFeature.Enabled ? [] : null);
        }

        var attached = await fileAttachments.AttachAsync(organizationId, authorAccountId, conversationIds, messageId, sharedAt, fileIds, cancellationToken);
        if (attached is null)
        {
            return (AttachmentInvalid.WithReason("attachments.files"), null);
        }

        await messages.AddAttachmentsAsync(organizationId, messageId, fileIds, cancellationToken);
        return (null, attached);
    }

    /// <summary>
    /// The messages with their files: one statement for the attachment rows of the whole page and one for the files' data (none when no message of the page carries
    /// a file). A forwarded copy shows its original's files unless the original is deleted or hidden by the plan (<c>forward.deleted</c>, <c>forward.hidden</c>: a copy
    /// never makes a hidden original's files visible); a <c>thread_broadcast</c> row shows its reply's. Tombstones carry none. With the flag off the field stays absent.
    /// </summary>
    private async Task<IReadOnlyList<MessageEntry>> WithAttachmentsAsync(IReadOnlyList<MessageEntry> entries, CancellationToken cancellationToken)
    {
        if (!attachmentLoader.Enabled || entries.Count == 0)
        {
            return entries;
        }

        var sources = new Guid[entries.Count];
        var wanted = new HashSet<Guid>();
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            sources[index] = entry switch
            {
                { DeletedAt: not null } => Guid.Empty,
                { ForwardOfMessageId: { } original } => entry.Forward is { Deleted: false, Hidden: false } ? original : Guid.Empty,
                _ => entry.ContentId,
            };
            if (sources[index] != Guid.Empty)
            {
                wanted.Add(sources[index]);
            }
        }

        var found = await attachmentLoader.LoadAsync(wanted, cancellationToken);
        var result = new MessageEntry[entries.Count];
        for (var index = 0; index < entries.Count; index++)
        {
            result[index] = entries[index].DeletedAt is not null
                ? entries[index]
                : entries[index] with { Attachments = found.GetValueOrDefault(sources[index]) ?? [] };
        }

        return result;
    }
}
