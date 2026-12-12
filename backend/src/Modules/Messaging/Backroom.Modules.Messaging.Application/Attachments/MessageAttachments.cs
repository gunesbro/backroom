using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Attachments;

/// <summary>
/// The files messages carry, read for a page: the attachment rows of all its messages in one statement (<c>message_attachments</c> by its primary key) and the
/// files' names, sizes and kinds from Files in one more (<see cref="IFileAttachments.DescribeAsync"/>), however many messages the page has. A file Files no
/// longer reports (deleted) is left out. Nothing is read when the flag is off.
/// </summary>
internal sealed class MessageAttachments(IMessageStore messages, IFileAttachments files, AttachmentsFeature feature, IOrganizationContext context)
{
    private static readonly IReadOnlyList<FileAttachment> s_none = [];

    public bool Enabled => feature.Enabled;

    /// <summary>The attachments of each message among <paramref name="messageIds"/> that has any, in their order in the message.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<FileAttachment>>> LoadAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        var result = new Dictionary<Guid, IReadOnlyList<FileAttachment>>();
        if (!feature.Enabled || messageIds.Count == 0)
        {
            return result;
        }

        var rows = await messages.ListAttachmentsAsync(messageIds, cancellationToken);
        if (rows.Count == 0)
        {
            return result;
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        var described = (await files.DescribeAsync(organizationId, [.. rows.Select(row => row.FileId)], cancellationToken)).ToDictionary(file => file.FileId);
        foreach (var group in rows.GroupBy(row => row.MessageId))
        {
            var shown = group.Where(row => described.ContainsKey(row.FileId)).Select(row => described[row.FileId]).ToList();
            if (shown.Count > 0)
            {
                result[group.Key] = shown;
            }
        }

        return result;
    }

    /// <summary>The attachments of one message (empty when it has none, or the flag is off).</summary>
    public async Task<IReadOnlyList<FileAttachment>> OfAsync(Guid messageId, CancellationToken cancellationToken) =>
        (await LoadAsync([messageId], cancellationToken)).GetValueOrDefault(messageId) ?? s_none;

    public static IReadOnlyList<LiveAttachment> ToLive(IEnumerable<FileAttachment> attachments) =>
        [.. attachments.Select(file => new LiveAttachment(file.FileId, file.Name, file.Size, KindName(file.Kind), file.HasThumbnail))];

    /// <summary>The lower-case name a kind is sent as (<c>document</c>, <c>image</c>, <c>spreadsheet</c>, <c>archive</c>, <c>other</c>).</summary>
    public static string KindName(FileKind kind) => kind switch
    {
        FileKind.Document => "document",
        FileKind.Image => "image",
        FileKind.Spreadsheet => "spreadsheet",
        FileKind.Archive => "archive",
        _ => "other",
    };
}
