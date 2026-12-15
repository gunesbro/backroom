using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Files.Application.Tabs;

/// <summary>
/// The Files tab of a conversation (docs/contracts/phase-2.md, flow 6 step 7 and "Server details (step 25, tabs)"; HTTP <c>GET .../conversations/{id}/files</c>): the
/// attached files uploaded to the conversation, newest first, optionally of one kind and one uploader. Read access is Messaging's
/// (<see cref="IConversationReadAccess"/>: an unknown conversation, one of another organization and one the caller cannot read are the same
/// <c>404 files.conversation_not_found</c>, before the filters or the cursor are looked at). What may be listed is decided per page by Messaging
/// (<see cref="IConversationFileVisibility"/>: the carrying message must be live, in the conversation or a thread of it, and not hidden by the plan); deleted,
/// expired, rejected, scanning and unattached files are not in the candidate statement at all, and neither is a file shared before the plan's moment (the files are ordered by the time of their message). The candidates are read in rounds of one page: a round whose
/// candidates Messaging drops reads the next one, so the page is as full as the data allows; after <see cref="MaxRounds"/> rounds a short page carries the
/// cursor after the last row shown (never one of a dropped file), so no row is skipped or repeated. Names come from <see cref="IFileStore.DescribeAsync"/> (the same description as a message
/// shows, thumbnails included) for the page's files only.
/// </summary>
internal sealed partial class ConversationFileService(
    ConversationFilesFeature feature,
    IConversationReadAccess conversations,
    IConversationFileVisibility visibility,
    IConversationFileStore store,
    IFileStore files,
    IOrganizationContext context,
    ILogger<ConversationFileService> logger)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>The most candidate rounds one request reads (each is at most one page of 101 rows).</summary>
    public const int MaxRounds = 4;

    public static readonly Error Unavailable =
        Error.NotFound("files.attachments_unavailable", "The Files tab is not available yet.");

    public static readonly Error PageInvalid =
        Error.Validation("files.page_invalid", "The page size must be between 1 and 100.");

    public static readonly Error CursorInvalid =
        Error.Validation("files.cursor_invalid", "The cursor is not one this list returned.");

    public static readonly Error KindInvalid =
        Error.Validation("files.kind_invalid", "The kind must be document, image, spreadsheet, archive or other.");

    public static readonly Error SharedByInvalid =
        Error.Validation("files.shared_by_invalid", "sharedBy must be an account id.");

    public async Task<Result<FileTabPage>> ListAsync(
        Guid accountId, Guid conversationId, string? kind, string? sharedBy, string? before, int? limit, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return PageInvalid;
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        if (!await conversations.CanReadAsync(organizationId, conversationId, accountId, cancellationToken))
        {
            return FileService.ConversationNotFound;
        }

        FileKind? wantedKind = null;
        if (kind is not null)
        {
            if (!FileKindNames.TryParse(kind, out var parsedKind))
            {
                return KindInvalid;
            }

            wantedKind = parsedKind;
        }

        Guid? uploader = null;
        if (sharedBy is not null)
        {
            if (!Guid.TryParse(sharedBy, out var parsedUploader) || parsedUploader == Guid.Empty)
            {
                return SharedByInvalid;
            }

            uploader = parsedUploader;
        }

        var cursorAt = DateTimeOffset.MaxValue;
        var cursorId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        if (before is not null && !FileTabCursor.TryDecode(before, out cursorAt, out cursorId))
        {
            return CursorInvalid;
        }

        var visibleFrom = await visibility.VisibleFromAsync(cancellationToken);
        // Files are listed by the time their message was sent, which the plan compares as well: a file shared before the plan's moment is not a candidate at all.
        var floor = visibleFrom ?? DateTimeOffset.MinValue;

        var shown = new List<(FileTabRow Row, ListableFile Carrier)>(pageSize);
        FileTabRow? lastLooked = null;
        var more = false;
        var exhausted = false;
        for (var round = 0; round < MaxRounds && !more && !exhausted; round++)
        {
            var batch = await store.ListAsync(organizationId, conversationId, wantedKind, uploader, cursorAt, cursorId, floor, pageSize + 1, cancellationToken);
            if (batch.Count == 0)
            {
                exhausted = true;
                break;
            }

            var listable = (await visibility.FilterAsync(organizationId, conversationId, [.. batch.Select(row => row.FileId)], cancellationToken))
                .ToDictionary(file => file.FileId);
            foreach (var row in batch)
            {
                if (listable.TryGetValue(row.FileId, out var carrier))
                {
                    if (shown.Count == pageSize)
                    {
                        // One more than asked for: another page follows, and it starts right after the last row shown.
                        more = true;
                        break;
                    }

                    shown.Add((row, carrier));
                }

                lastLooked = row;
            }

            exhausted = !more && batch.Count < pageSize + 1;
            if (lastLooked is { } looked)
            {
                (cursorAt, cursorId) = (looked.CreatedAt, looked.FileId);
            }
        }

        string? next = null;
        if (more)
        {
            next = FileTabCursor.Encode(shown[^1].Row.CreatedAt, shown[^1].Row.FileId);
        }
        else if (!exhausted && lastLooked is { } resumeAfter)
        {
            // The rounds ran out before the walk did. A cursor only ever names a row that was listed (a file Messaging dropped is never named, nor is its time or its
            // kind or uploader revealed through the filters): with a row shown, the next page starts after the last one shown (it meets the dropped rows again, and
            // shows what follows them); with none shown (a run of more than four pages of dropped candidates, which the plan's exact floor makes a race at most: a
            // carrier deleted after its file was read) it starts after the last row looked at, so a client always moves on.
            next = shown.Count > 0
                ? FileTabCursor.Encode(shown[^1].Row.CreatedAt, shown[^1].Row.FileId)
                : FileTabCursor.Encode(resumeAfter.CreatedAt, resumeAfter.FileId);
        }

        var described = shown.Count == 0
            ? []
            : (await files.DescribeAsync(organizationId, [.. shown.Select(item => item.Row.FileId)], cancellationToken)).ToDictionary(file => file.FileId);
        var items = new List<FileTabItem>(shown.Count);
        foreach (var (row, carrier) in shown)
        {
            // A file deleted since the candidates were read is no longer attached and not described.
            if (described.TryGetValue(row.FileId, out var file))
            {
                items.Add(new FileTabItem(file.FileId, file.Name, file.Size, FileKindNames.Of(file.Kind), file.HasThumbnail, row.UploaderAccountId, carrier.MessageId, row.CreatedAt, carrier.ThreadId, carrier.RootMessageId));
            }
        }

        LogListed(logger, conversationId, organizationId, accountId, items.Count);
        return new FileTabPage(items, next);
    }

    // Ids and a count only: never a name.
    [LoggerMessage(EventId = 20, Level = LogLevel.Debug, Message = "Files tab of conversation {ConversationId} of organization {OrganizationId} read by account {AccountId}: {Count} files.")]
    private static partial void LogListed(ILogger logger, Guid conversationId, Guid organizationId, Guid accountId, int count);
}
