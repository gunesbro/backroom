using System.Globalization;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;

namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// The caller's conversations (docs/contracts/phase-2.md, "HTTP APIs": <c>GET /conversations</c>): the open, unarchived
/// conversations the account is a member of, so a private conversation is listed only to its members; with
/// <c>archived=true</c> the archived ones instead, which stay readable to their members, so that they can be reached
/// (and unarchived by those allowed). The endpoint has checked the organization membership.
/// <para>
/// With <c>Features:ReadState</c> every item carries the caller's read state and unread count (flow 3 "Unread"), computed in the page's one
/// statement (docs/adr/0011: one <c>LATERAL</c> query per page, capped at 100 per conversation), and the page carries the cell epoch those
/// numbers belong to; without a confirmed epoch the list answers <c>503 cell.epoch_unconfirmed</c> like every read that carries a number.
/// </para>
/// <para>
/// With <c>Features:DirectMessages</c> an item of a DM or group DM carries the other open members (<c>participantAccountIds</c>, at most 8), read for the page's
/// rows in the same statement.
/// </para>
/// </summary>
internal sealed class ConversationService(
    IConversationStore conversations, IOrganizationContext context, ICellEpoch cellEpoch, ReadStateFeature readState, DirectMessagesFeature directMessages)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    public static readonly Error PageInvalid =
        Error.Validation("messaging.page_invalid", "The page size must be between 1 and 100.");

    public static readonly Error CursorInvalid =
        Error.Validation("messaging.cursor_invalid", "The cursor is not one this list returned.");

    public async Task<Result<ConversationPage>> ListAsync(Guid accountId, bool archived, string? after, int? limit, CancellationToken cancellationToken)
    {
        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return PageInvalid;
        }

        var cursorAt = DateTimeOffset.MaxValue;
        var cursorId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        if (after is not null && !ConversationCursor.TryDecode(after, out cursorAt, out cursorId))
        {
            return CursorInvalid;
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

        string? epoch = null;
        if (readState.Enabled)
        {
            if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } confirmed)
            {
                return MessageService.EpochUnconfirmed;
            }

            epoch = confirmed.ToString(CultureInfo.InvariantCulture);
        }

        // One more than asked for tells whether another page follows.
        var found = await conversations.ListForAccountAsync(organizationId, accountId, archived, cursorAt, cursorId, pageSize + 1, readState.Enabled, directMessages.Enabled, cancellationToken);
        return found.Count > pageSize
            ? new ConversationPage([.. found.Take(pageSize)], ConversationCursor.Encode(found[pageSize - 1].SortAt, found[pageSize - 1].Id), epoch)
            : new ConversationPage(found, null, epoch);
    }
}
