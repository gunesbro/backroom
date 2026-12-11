using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Sidebar;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Application.Sync;

/// <summary>
/// The sync delta and the snapshot (docs/contracts/phase-2.md, flow 3 "Sync" and "Server details (step 14)"; docs/adr/0011). The endpoint has
/// checked the organization membership; every statement names the caller's account.
/// <list type="bullet">
/// <item>The delta walks the account's feed rows after a cursor, then the compact state of every conversation the person is in. A feed row is
/// returned only if the reader may still read what it names (rows outlive membership); filtered rows still advance the cursor.</item>
/// <item>The snapshot is built from the source tables inside one <c>REPEATABLE READ</c> transaction (the route begins its unit of work that way)
/// and comes with the feed position it is consistent with, read first.</item>
/// </list>
/// Behind <c>Features:ActivityFeed</c>. Ids and counts only in logs.
/// </summary>
internal sealed partial class SyncService(
    ISyncStore sync,
    IConversationStore conversations,
    IThreadStore threads,
    IOrganizationContext context,
    ICellEpoch cellEpoch,
    ActivityFeed feed,
    ReadStateFeature readState,
    ThreadsFeature threadsFeature,
    DirectMessagesFeature directMessages,
    ISidebarStore sidebar,
    SidebarPrefsFeature sidebarPrefs,
    TimeProvider timeProvider,
    Backroom.Modules.Messaging.Application.History.HistoryBoundaries boundaries,
    ILogger<SyncService> logger)
{
    public const int DefaultPageSize = 500;
    public const int MaxPageSize = 500;

    /// <summary>Open mentions looks at the person's newest this-many mentions, so its work stays bounded however many they have.</summary>
    public const int MentionScanLimit = 5000;

    public const int MaxOpenMentions = 500;
    public const int MaxFollowedThreads = 500;

    /// <summary>ADR 0011: a <c>feed_pending</c> row older than this no longer sets <c>pending</c>; it sets <c>degraded</c>.</summary>
    public static readonly TimeSpan PendingWindow = TimeSpan.FromMinutes(5);

    public static readonly Error SyncUnavailable =
        Error.NotFound("messaging.sync_unavailable", "Sync is not available yet.");

    public static readonly Error SyncInvalid =
        Error.Validation("messaging.sync_invalid", "The page size must be between 1 and 500; the reason names what was refused.");

    /// <summary><c>GET .../sync?since=&amp;limit=</c>.</summary>
    public async Task<Result<DeltaPage>> DeltaAsync(Guid accountId, string? since, int? limit, CancellationToken cancellationToken)
    {
        if (!feed.Enabled)
        {
            return SyncUnavailable;
        }

        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return SyncInvalid.WithReason("limit");
        }

        if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } epoch)
        {
            return MessageService.EpochUnconfirmed;
        }

        var began = timeProvider.GetUtcNow();
        var organizationId = OrganizationId;
        long feedSeq = 0;
        DeltaToken? token = null;
        if (since is not null && (!SyncTokens.TryDecodeSince(since, out var sinceEpoch, out feedSeq, out token) || sinceEpoch != epoch))
        {
            LogResync(logger, organizationId, accountId, "malformed_or_epoch");
            return MessageService.ResyncRequired;
        }

        var activity = new List<SyncActivity>();
        var skipped = 0;
        var cursor = feedSeq;
        var afterId = Guid.Empty;
        if (token is { InConversations: true } inConversations)
        {
            afterId = inConversations.AfterConversationId;
        }
        else
        {
            var position = await sync.GetFeedPositionAsync(organizationId, accountId, cancellationToken);
            if (feedSeq > position.LastSeq)
            {
                LogResync(logger, organizationId, accountId, "ahead");
                return MessageService.ResyncRequired;
            }

            // Rows after the cursor were deleted by retention: the oldest stored number is more than the next one, or nothing is stored
            // while the feed has reached past the cursor.
            if (position.OldestSeq is { } oldest ? oldest > feedSeq + 1 : position.LastSeq > feedSeq)
            {
                LogResync(logger, organizationId, accountId, "too_old");
                return MessageService.ResyncRequired;
            }

            // One more than asked for tells whether another page of the feed follows.
            var rows = await sync.ListActivityAsync(organizationId, accountId, feedSeq, pageSize + 1, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
            var more = rows.Count > pageSize;
            var scanned = more ? rows.Take(pageSize).ToList() : rows;

            // A person's numbers are gapless (the cursor row is advanced under its lock and only retention deletes, oldest first), so a row that does
            // not follow the previous one means rows are gone (retention running while the walk is under way): resync, never skip silently.
            for (var index = 0; index < scanned.Count; index++)
            {
                if (scanned[index].FeedSeq != feedSeq + index + 1)
                {
                    LogResync(logger, organizationId, accountId, "gap");
                    return MessageService.ResyncRequired;
                }
            }

            if (scanned.Count > 0)
            {
                cursor = scanned[^1].FeedSeq;
            }

            // The feed ends where the cursor row says (read before the rows, so new rows can only add to it): rows missing at its end are gone too.
            if (!more && cursor < position.LastSeq)
            {
                LogResync(logger, organizationId, accountId, "gap");
                return MessageService.ResyncRequired;
            }

            activity = await FilterAsync(organizationId, accountId, scanned, cancellationToken);
            skipped = scanned.Count - activity.Count;
            if (more)
            {
                var flags = await sync.GetFlagsAsync(organizationId, began, cancellationToken);
                LogDelta(logger, organizationId, accountId, activity.Count, skipped, 0, last: false);
                return new DeltaPage(epoch, activity, [], SyncTokens.Encode(new DeltaToken(epoch, false, cursor, Guid.Empty)), null, flags);
            }
        }

        if (token is { InConversations: true } resumed)
        {
            cursor = resumed.FeedSeq;
        }

        var found = await sync.ListConversationsAsync(
            organizationId, accountId, afterId, pageSize + 1, readState.Enabled, withParticipants: false, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
        var hasNext = found.Count > pageSize;
        var page = await WithPrefsAsync(organizationId, accountId, hasNext ? found.Take(pageSize).ToList() : found, cancellationToken);
        var pageFlags = await sync.GetFlagsAsync(organizationId, began, cancellationToken);
        LogDelta(logger, organizationId, accountId, activity.Count, skipped, page.Count, last: !hasNext);
        return hasNext
            ? new DeltaPage(epoch, activity, page, SyncTokens.Encode(new DeltaToken(epoch, true, cursor, page[^1].Id)), null, pageFlags)
            : new DeltaPage(
                epoch, activity, page, null, SyncTokens.EncodeCursor(epoch, cursor), pageFlags,
                sidebarPrefs.Enabled ? SidebarService.WithDefaults(await sidebar.ListSectionsAsync(organizationId, accountId, cancellationToken)) : null);
    }

    /// <summary><c>GET .../sync/snapshot?after=&amp;limit=</c>.</summary>
    public async Task<Result<SnapshotPage>> SnapshotAsync(Guid accountId, string? after, int? limit, CancellationToken cancellationToken)
    {
        if (!feed.Enabled)
        {
            return SyncUnavailable;
        }

        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return SyncInvalid.WithReason("limit");
        }

        if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } epoch)
        {
            return MessageService.EpochUnconfirmed;
        }

        var organizationId = OrganizationId;
        long cursorSeq;
        var afterId = Guid.Empty;
        var first = after is null;
        if (first)
        {
            // The feed position first, then the state: the state is at least as new as the cursor (a feed row is written after its change).
            cursorSeq = (await sync.GetFeedPositionAsync(organizationId, accountId, cancellationToken)).LastSeq;
        }
        else
        {
            if (!SyncTokens.TryDecodeSnapshot(after, out var token))
            {
                return ConversationService.CursorInvalid;
            }

            if (token.Epoch != epoch)
            {
                LogResync(logger, organizationId, accountId, "snapshot_epoch");
                return MessageService.ResyncRequired;
            }

            cursorSeq = token.CursorSeq;
            afterId = token.AfterConversationId;
        }

        var found = await sync.ListConversationsAsync(
            organizationId, accountId, afterId, pageSize + 1, readState.Enabled, directMessages.Enabled, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
        var hasNext = found.Count > pageSize;
        var page = await WithPrefsAsync(organizationId, accountId, hasNext ? found.Take(pageSize).ToList() : found, cancellationToken);
        IReadOnlyList<FollowedThread>? followed = null;
        IReadOnlyList<SidebarSection>? sections = null;
        IReadOnlyList<OpenMention>? mentions = null;
        if (first)
        {
            if (threadsFeature.Enabled)
            {
                followed = ThreadService.WithoutPhantoms(await threads.ListFollowedAsync(
                    organizationId, accountId, DateTimeOffset.MaxValue, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), MaxFollowedThreads, unreadOnly: true, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken), unreadOnly: true);
            }

            if (sidebarPrefs.Enabled)
            {
                sections = SidebarService.WithDefaults(await sidebar.ListSectionsAsync(organizationId, accountId, cancellationToken));
            }

            if (readState.Enabled)
            {
                mentions = await sync.ListOpenMentionsAsync(organizationId, accountId, MentionScanLimit, MaxOpenMentions, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
            }
        }

        LogSnapshot(logger, organizationId, accountId, first, page.Count, followed?.Count ?? 0, mentions?.Count ?? 0);
        var cursor = SyncTokens.EncodeCursor(epoch, cursorSeq);
        return new SnapshotPage(
            epoch, cursor, page, hasNext ? SyncTokens.Encode(new SnapshotToken(epoch, cursorSeq, page[^1].Id)) : null, followed, mentions, sections);
    }

    // The person's own prefs of the page's conversations, in one more statement (never one per row); the same `ToPrefs` as the list, so hidden and muted agree.
    private async Task<IReadOnlyList<SyncConversation>> WithPrefsAsync(
        Guid organizationId, Guid accountId, IReadOnlyList<SyncConversation> page, CancellationToken cancellationToken)
    {
        if (!sidebarPrefs.Enabled)
        {
            return page;
        }

        var stored = page.Count == 0
            ? new Dictionary<Guid, StoredPrefs>()
            : await sidebar.GetPrefsAsync(organizationId, accountId, [.. page.Select(item => item.Id)], cancellationToken);
        var now = timeProvider.GetUtcNow();
        return [.. page.Select(item => item with { Prefs = stored.TryGetValue(item.Id, out var row) ? row.ToPrefs(item.LastMessageSeq, now) : ConversationPrefs.Default })];
    }

    /// <summary>
    /// The rows the reader may still have: the same check the writer used (active organization member, which the endpoint has established, and may
    /// read the conversation now), batched per page. A <c>removed</c> row names a conversation the person already knew, so it needs only that they
    /// are not an open member of it again; <c>invitation_accepted</c> names nothing.
    /// </summary>
    private async Task<List<SyncActivity>> FilterAsync(Guid organizationId, Guid accountId, IReadOnlyList<SyncActivity> rows, CancellationToken cancellationToken)
    {
        var readableIds = new HashSet<Guid>();
        var removedIds = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (row.ConversationId is not { } conversationId || string.Equals(row.Kind, ActivityKinds.InvitationAccepted, StringComparison.Ordinal))
            {
                // No conversation to check: such a row is kept below only if it is an invitation_accepted one.
                continue;
            }

            (string.Equals(row.Kind, ActivityKinds.Removed, StringComparison.Ordinal) ? removedIds : readableIds).Add(conversationId);
        }

        var readable = readableIds.Count == 0
            ? new HashSet<Guid>()
            : new HashSet<Guid>(await conversations.ReadableConversationsAsync(organizationId, accountId, readableIds, cancellationToken));
        var member = removedIds.Count == 0
            ? new HashSet<Guid>()
            : new HashSet<Guid>(await sync.OpenMembershipsAmongAsync(organizationId, accountId, removedIds, cancellationToken));
        var kept = new List<SyncActivity>(rows.Count);
        foreach (var row in rows)
        {
            // A row pointing into history the plan hides is left out (docs/contracts/phase-2.md, flow 12), whatever its kind.
            if (row.Hidden)
            {
                continue;
            }

            if (string.Equals(row.Kind, ActivityKinds.InvitationAccepted, StringComparison.Ordinal))
            {
                kept.Add(row);
            }
            // Fail closed: only invitation_accepted names no conversation (the table has a check for it); any other row without one is dropped.
            else if (row.ConversationId is { } conversationId
                && (string.Equals(row.Kind, ActivityKinds.Removed, StringComparison.Ordinal) ? !member.Contains(conversationId) : readable.Contains(conversationId)))
            {
                kept.Add(row);
            }
        }

        return kept;
    }

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids and counts only.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Sync delta in organization {OrganizationId} for account {AccountId}: {Rows} feed rows, {Skipped} skipped, {Conversations} conversations, last page {Last}.")]
    private static partial void LogDelta(ILogger logger, Guid organizationId, Guid accountId, int rows, int skipped, int conversations, bool last);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Sync in organization {OrganizationId} for account {AccountId} needs a full resync: {Reason}.")]
    private static partial void LogResync(ILogger logger, Guid organizationId, Guid accountId, string reason);

    [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Sync snapshot in organization {OrganizationId} for account {AccountId}: first page {First}, {Conversations} conversations, {Threads} followed threads, {Mentions} open mentions.")]
    private static partial void LogSnapshot(ILogger logger, Guid organizationId, Guid accountId, bool first, int conversations, int threads, int mentions);
}
