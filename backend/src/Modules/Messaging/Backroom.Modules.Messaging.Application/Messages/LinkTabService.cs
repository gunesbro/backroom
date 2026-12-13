using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.History;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// The Links tab of a conversation (docs/contracts/phase-2.md, flow 6 step 7 and "Server details (step 25, tabs)"; HTTP <c>GET .../conversations/{id}/links</c>):
/// the <c>http</c> and <c>https</c> addresses in the link marks of its messages, newest message first, one item per link. Read access is the history read's (an unknown
/// conversation, one of another organization and one the caller cannot read are the same <c>404 messaging.conversation_not_found</c>, checked before the page or the
/// cursor is looked at), and the plan's boundary is applied by number in the same statement as the history read does. A link row exists only while its message is live
/// and has that content (a delete removes it, an edit replaces it), and the addresses are sent as stored: nothing is fetched or previewed. Behind <c>Features:RichText</c>
/// (the link rows come from rich text only). The statement is bounded by the page size (1 to 100) and served by <c>message_links_conversation_idx</c>, so a filter that drops
/// rows (the boundary) never leaves a short page.
/// </summary>
internal sealed partial class LinkTabService(
    RichText richText,
    IConversationStore conversations,
    IConversationTabStore tabs,
    HistoryBoundaries boundaries,
    IOrganizationContext context,
    ILogger<LinkTabService> logger)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>The slack the scan's time floor keeps below the plan's moment: <c>created_at</c> is taken before the commit that numbers the message.</summary>
    private static readonly TimeSpan s_floorSlack = TimeSpan.FromHours(1);

    public static readonly Error LinksUnavailable =
        Error.NotFound("messaging.links_unavailable", "The Links tab is not available yet.");

    public async Task<Result<LinkPage>> ListAsync(Guid accountId, Guid conversationId, string? before, int? limit, CancellationToken cancellationToken)
    {
        if (!richText.Enabled)
        {
            return LinksUnavailable;
        }

        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return ConversationService.PageInvalid;
        }

        var cursorAt = DateTimeOffset.MaxValue;
        var cursorId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var cursorPosition = 0;
        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        if (await conversations.FindAsync(organizationId, conversationId, accountId, cancellationToken) is not { CanRead: true })
        {
            return MessageService.ConversationNotFound;
        }

        if (before is not null && !LinkCursor.TryDecode(before, out cursorAt, out cursorId, out cursorPosition))
        {
            return ConversationService.CursorInvalid;
        }

        var boundary = await boundaries.GetAsync(conversationId, cancellationToken);
        var visibleFromSeq = boundary?.VisibleFromSeq ?? 0;
        var floor = boundary is null ? DateTimeOffset.MinValue : boundary.VisibleFrom - s_floorSlack;

        // One more than asked for tells whether another page follows.
        var found = await tabs.ListLinksAsync(organizationId, conversationId, cursorAt, cursorId, cursorPosition, pageSize + 1, visibleFromSeq, floor, cancellationToken);
        var page = found.Count > pageSize ? [.. found.Take(pageSize)] : found;
        var last = page.Count > 0 ? page[^1] : null;
        var next = found.Count > pageSize ? LinkCursor.Encode(last!.CreatedAt, last.MessageId, last.Position) : null;
        LogListed(logger, conversationId, organizationId, accountId, page.Count);
        return new LinkPage(page, next);
    }

    // Ids and a count only: never an address.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Links tab of conversation {ConversationId} of organization {OrganizationId} read by account {AccountId}: {Count} links.")]
    private static partial void LogListed(ILogger logger, Guid conversationId, Guid organizationId, Guid accountId, int count);
}
