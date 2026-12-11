using System.Globalization;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Sidebar;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Organization.Contracts;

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
    IConversationStore conversations,
    IOrganizationContext context,
    ICellEpoch cellEpoch,
    ReadStateFeature readState,
    DirectMessagesFeature directMessages,
    SidebarPrefsFeature sidebarPrefs,
    Sidebar.ISidebarStore sidebarStore,
    IMemberNames memberNames,
    TimeProvider timeProvider,
    Backroom.Modules.Messaging.Application.History.HistoryBoundaries boundaries)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>The most people the name search looks at: the other members of the caller's DMs and group DMs.</summary>
    public const int MaxPartnerCandidates = 20_000;

    public static readonly Error PageInvalid =
        Error.Validation("messaging.page_invalid", "The page size must be between 1 and 100.");

    public static readonly Error CursorInvalid =
        Error.Validation("messaging.cursor_invalid", "The cursor is not one this list returned.");

    public static readonly Error FilterInvalid =
        Error.Validation("messaging.filter_invalid", "The filter, kind or search text of the list is not valid; the reason names which.");

    public async Task<Result<ConversationPage>> ListAsync(
        Guid accountId, bool archived, string? after, int? limit, string? filter, string? kind, string? q, CancellationToken cancellationToken)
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

        // The filters belong to the sidebar prefs: without the flag the three parameters are ignored.
        var withPrefs = sidebarPrefs.Enabled;
        if (withPrefs)
        {
            if (filter is not null && !ConversationFilters.IsKnown(filter))
            {
                return FilterInvalid.WithReason("filter");
            }

            if (string.Equals(filter, ConversationFilters.Unread, StringComparison.Ordinal) && !readState.Enabled)
            {
                return FilterInvalid.WithReason("unread_unavailable");
            }

            if (kind is not null && kind is not (ConversationFilters.DirectKind or ConversationKinds.PublicChannel or ConversationKinds.PrivateChannel or ConversationKinds.Dm or ConversationKinds.GroupDm))
            {
                return FilterInvalid.WithReason("kind");
            }
        }
        else
        {
            (filter, kind, q) = (null, null, null);
        }

        var search = q?.Trim();
        if (search is not null && (search.Length is 0 or > IMemberNames.MaxNameQueryLength))
        {
            return FilterInvalid.WithReason("q");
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

        // The people whose names match, then the DMs they are in: a person only ever sees conversations they are in, and no name leaves here.
        IReadOnlyList<Guid>? participantIds = null;
        if (search is not null)
        {
            participantIds = await MatchingPartnersAsync(organizationId, accountId, search, cancellationToken);
            if (participantIds.Count == 0)
            {
                return new ConversationPage([], null, epoch);
            }
        }

        // One more than asked for tells whether another page follows.
        var found = await conversations.ListForAccountAsync(
            new ConversationListQuery(
                organizationId, accountId, archived, cursorAt, cursorId, pageSize + 1, readState.Enabled, directMessages.Enabled, withPrefs, filter, kind, participantIds,
                timeProvider.GetUtcNow(), await boundaries.VisibleFromAsync(cancellationToken)),
            cancellationToken);
        return found.Count > pageSize
            ? new ConversationPage([.. found.Take(pageSize)], ConversationCursor.Encode(found[pageSize - 1].SortAt, found[pageSize - 1].Id), epoch)
            : new ConversationPage(found, null, epoch);
    }

    // The candidates are the other open members of the caller's DMs and group DMs (bounded by their memberships), checked against the names in batches, so
    // no match is lost to a cap however large the organization is.
    private async Task<IReadOnlyList<Guid>> MatchingPartnersAsync(Guid organizationId, Guid accountId, string search, CancellationToken cancellationToken)
    {
        var partners = await sidebarStore.ListDirectPartnersAsync(organizationId, accountId, MaxPartnerCandidates, cancellationToken);
        var matching = new List<Guid>();
        foreach (var batch in partners.Chunk(IMemberNames.MaxAccountsPerNameFilter))
        {
            matching.AddRange(await memberNames.FilterActiveByNamePrefixAsync(batch, search, cancellationToken));
        }

        return matching;
    }
}
