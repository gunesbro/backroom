using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// Read state and seen (docs/contracts/phase-2.md, flow 3 "Read state" and flow 2 "Seen"; docs/adr/0011, "Read state on the server").
/// <list type="bullet">
/// <item>An automatic read moves forward only, and only with the version the client last saw; an older version changes nothing and answers
/// the current state (<c>409 messaging.read_state_stale</c>). An explicit "mark read" or "mark unread" sets the value and bumps the version,
/// so an older automatic read from another device cannot undo it.</item>
/// <item><c>seen_seq</c> moves only with automatic reads (owner decision 20: seen means shown) and never moves back; explicit marks, mark all
/// read and sends leave it, so "mark unread" does not take back "seen" and "mark read" does not claim it.
/// When it moves in a DM or group DM, the authors of messages in the newly seen range are told through their own account group only
/// (<c>SeenChanged</c>), each clipped to their own newest message there; nobody else learns how far the person read.</item>
/// <item>Every change is announced to the person's own account group (<c>ReadStateChanged</c>) after the commit.</item>
/// </list>
/// Read state is personal: every statement names the caller's account, never one taken from the request.
/// </summary>
internal sealed partial class ReadStateService(
    IReadStateStore readStates,
    IConversationStore conversations,
    AfterCommitLiveEvents liveEvents,
    IOrganizationContext context,
    ICellEpoch cellEpoch,
    ReadStateFeature feature,
    TimeProvider timeProvider,
    Backroom.Modules.Messaging.Application.History.HistoryBoundaries boundaries,
    ILogger<ReadStateService> logger)
{
    /// <summary>"Mark all read" writes the person's conversations in statements of at most this many (contract: batches of 1,000).</summary>
    public const int MarkAllBatchSize = 1000;

    /// <summary>
    /// More than the membership limit (10,000) allows in batches; a guard against a loop that does not end, never reached by real data
    /// (concurrent joins can pass the limit only by their number).
    /// </summary>
    private const int MaxMarkAllBatches = 20;

    /// <summary>The most people a seen list of a DM or group DM names (a group DM has at most 9 people, the author among them).</summary>
    public const int MaxSeenAccounts = 8;

    public static readonly Error ReadStateUnavailable =
        Error.NotFound("messaging.read_state_unavailable", "Read state is not available yet.");

    public static readonly Error ReadStateInvalid =
        Error.Validation("messaging.read_state_invalid", "A read state needs a mode of auto or explicit, a last read number of 0 or more and, for auto, the version last seen; the reason names what was refused.");

    public static readonly Error ReadStateStale =
        Error.Conflict("messaging.read_state_stale", "The read state changed on another device; adopt the current one.");

    public static readonly Error NotAuthor =
        Error.Forbidden("messaging.not_author", "Only the author can see who has seen a message.");

    /// <summary>
    /// <c>PUT .../conversations/{id}/read-state</c>. <paramref name="epoch"/> must be the cell's current one and <paramref name="lastReadSeq"/>
    /// at most the conversation's change counter, else <c>409 messaging.resync_required</c>.
    /// </summary>
    public async Task<Result<ReadStateAnswer>> SetAsync(
        Guid accountId, Guid conversationId, string? epoch, long? lastReadSeq, long? version, string? mode, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return ReadStateUnavailable;
        }

        var explicitMode = string.Equals(mode, ReadStateModes.Explicit, StringComparison.Ordinal);
        if (!explicitMode && !string.Equals(mode, ReadStateModes.Auto, StringComparison.Ordinal))
        {
            return ReadStateInvalid.WithReason("mode");
        }

        if (lastReadSeq is not ({ } position and >= 0))
        {
            return ReadStateInvalid.WithReason("last_read_seq");
        }

        // An explicit change does not depend on the version; an automatic read is applied only with the one the client last saw.
        if (!explicitMode && version is not >= 0)
        {
            return ReadStateInvalid.WithReason("version");
        }

        var organizationId = OrganizationId;
        var access = await conversations.FindAsync(organizationId, conversationId, accountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return MessageService.ConversationNotFound;
        }

        if (await EpochAsync(cancellationToken) is not { } current)
        {
            return MessageService.EpochUnconfirmed;
        }

        // The position is a number of this cell: it needs this epoch, and it cannot be ahead of the conversation's counter.
        if (epoch is null || epoch.Length > MessageService.MaxEpochLength || !string.Equals(epoch, current, StringComparison.Ordinal)
            || position > access.ChangeSeq)
        {
            return MessageService.ResyncRequired;
        }

        var now = StoredTime.Now(timeProvider);

        // At most two rounds: a first row written by a concurrent request between the lock (which found none) and the insert is locked
        // and read in the second.
        for (var round = 0; ; round++)
        {
            var stored = await readStates.LockAsync(accountId, conversationId, cancellationToken);
            var before = stored ?? new ReadState(await readStates.DefaultLastReadSeqAsync(organizationId, conversationId, accountId, cancellationToken), 0, 0);
            ReadState after;
            var stale = !explicitMode && version != before.Version;
            if (explicitMode)
            {
                after = new ReadState(position, before.SeenSeq, before.Version + 1);
            }
            else
            {
                // What was shown moves seen whatever the version (owner decision 20: seen means shown), also when an explicit mark already
                // put the read position past it. The read position itself moves forward only with the current version; a stale read
                // leaves it and answers the current state.
                after = new ReadState(
                    stale ? before.LastReadSeq : Math.Max(before.LastReadSeq, position), Math.Max(before.SeenSeq, position), before.Version);
                if (after == before)
                {
                    // Nothing to write and nothing to announce.
                    return new ReadStateAnswer(before.LastReadSeq, before.Version, current, stale);
                }
            }

            if (stored is not null)
            {
                await readStates.UpdateAsync(accountId, conversationId, after, now, cancellationToken);
            }
            else if (!await readStates.InsertAsync(organizationId, accountId, conversationId, after, now, cancellationToken))
            {
                if (round > 0)
                {
                    throw new InvalidOperationException("The read state row exists by its key but could not be locked.");
                }

                continue;
            }

            // The read state itself changed only if the position or the version did (a move of seen alone is the author's news, not the reader's).
            if (after.LastReadSeq != before.LastReadSeq || after.Version != before.Version)
            {
                liveEvents.Add(new ReadStateChangedPayload(organizationId, accountId, conversationId, after.LastReadSeq, after.Version, current));
            }

            if (IsDirect(access.Kind) && after.SeenSeq > before.SeenSeq)
            {
                await AnnounceSeenAsync(organizationId, accountId, current, [new SeenAdvance(conversationId, before.SeenSeq, after.SeenSeq)], cancellationToken);
            }

            LogReadStateChanged(logger, conversationId, organizationId, accountId);
            return new ReadStateAnswer(after.LastReadSeq, after.Version, current, stale);
        }
    }

    /// <summary>
    /// <c>POST .../read-states/mark-all-read</c>: every open membership with unread messages is marked read up to its newest message,
    /// explicitly (the version is bumped), in batches of <see cref="MarkAllBatchSize"/>; conversations without unread messages are not
    /// written; one <c>ReadStatesReset</c> to the person's account group announces the whole request.
    /// </summary>
    public async Task<Result> MarkAllReadAsync(Guid accountId, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return ReadStateUnavailable;
        }

        if (await EpochAsync(cancellationToken) is not { } current)
        {
            return MessageService.EpochUnconfirmed;
        }

        var organizationId = OrganizationId;
        var now = StoredTime.Now(timeProvider);
        var after = Guid.Empty;
        var marked = 0;
        for (var batch = 0; batch < MaxMarkAllBatches; batch++)
        {
            var unread = await readStates.ListUnreadMembershipsAsync(organizationId, accountId, after, MarkAllBatchSize, cancellationToken);
            if (unread.Count == 0)
            {
                break;
            }

            // Explicit: seen_seq stays and no SeenChanged is sent (owner decision 20).
            var written = await readStates.MarkReadAsync(organizationId, accountId, unread, now, cancellationToken);
            marked += written.Count;
            after = unread[^1].ConversationId;
            if (unread.Count < MarkAllBatchSize)
            {
                break;
            }
        }

        // One event however many conversations were marked: the person's clients refetch the conversation list.
        if (marked > 0)
        {
            liveEvents.Add(new ReadStatesResetPayload(organizationId, accountId, current));
        }

        LogMarkedAllRead(logger, marked, organizationId, accountId);
        return Result.Success;
    }

    /// <summary>
    /// A message sent by <paramref name="accountId"/> moves its own read state to the message (docs/adr/0011, "Own messages") in the send's
    /// transaction. It does not move <c>seen_seq</c> (owner decision 20: only messages shown, through automatic reads, count as seen) and
    /// announces nothing: the version stays, and the sender's devices advance their own read state on their own <c>MessagePosted.v2</c>.
    /// </summary>
    public async Task AdvanceOnSendAsync(Guid organizationId, Guid accountId, Guid conversationId, long seq, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return;
        }

        await readStates.AdvanceOnSendAsync(organizationId, accountId, conversationId, seq, StoredTime.Now(timeProvider), cancellationToken);
    }

    /// <summary>
    /// <c>GET .../messages/{id}/seen</c>: only the message's author, and only while they can read the conversation. A message that does not
    /// exist, is deleted or is in a conversation the caller cannot read answers <c>404 messaging.message_not_found</c>, like every message
    /// route; a reader who is not the author gets <c>403 messaging.not_author</c>.
    /// </summary>
    public async Task<Result<MessageSeen>> SeenAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return ReadStateUnavailable;
        }

        // A message the plan hides is unknown here too (docs/contracts/phase-2.md, flow 12).
        if (await readStates.FindSeenTargetAsync(messageId, cancellationToken) is not { Deleted: false } target
            || await conversations.FindAsync(OrganizationId, target.ConversationId, accountId, cancellationToken) is not { CanRead: true } access
            || await boundaries.HidesAsync(target.ConversationId, target.Seq, cancellationToken))
        {
            return MessageService.MessageNotFound;
        }

        // No seen for replies in threads in step 12 (docs/contracts/phase-2.md, flow 1 "Threads", server details): a reply answers as unknown.
        if (access.IsThread)
        {
            return MessageService.MessageNotFound;
        }

        if (target.AuthorAccountId != accountId)
        {
            return NotAuthor;
        }

        return IsDirect(access.Kind)
            ? new MessageSeen(null, await readStates.ListSeenAsync(target.ConversationId, target.Seq, accountId, MaxSeenAccounts, cancellationToken))
            : new MessageSeen(await readStates.CountSeenAsync(target.ConversationId, target.Seq, accountId, cancellationToken), null);
    }

    /// <summary>
    /// <c>SeenChanged</c> to each author of messages in the newly seen ranges, to their own account group, with their own newest message
    /// there: the fan-out rule of the contract (flow 2 "Seen"; decision 20) lives here and nowhere else.
    /// </summary>
    private async Task AnnounceSeenAsync(Guid organizationId, Guid readerAccountId, string epoch, IReadOnlyList<SeenAdvance> advances, CancellationToken cancellationToken)
    {
        foreach (var author in await readStates.SeenAuthorsAsync(readerAccountId, advances, cancellationToken))
        {
            liveEvents.AddSeen(author.AuthorAccountId, new SeenChangedPayload(organizationId, author.ConversationId, readerAccountId, author.SeenUpToSeq, epoch));
        }
    }

    // Seen is per person only in DMs and group DMs; channels give a count and get no live seen events.
    private static bool IsDirect(string kind) =>
        string.Equals(kind, ConversationKinds.Dm, StringComparison.Ordinal) || string.Equals(kind, ConversationKinds.GroupDm, StringComparison.Ordinal);

    private async ValueTask<string?> EpochAsync(CancellationToken cancellationToken) =>
        await cellEpoch.ConfirmedEpochAsync(cancellationToken) is { } epoch ? epoch.ToString(CultureInfo.InvariantCulture) : null;

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids and counts only.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Read state of conversation {ConversationId} in organization {OrganizationId} changed for account {AccountId}.")]
    private static partial void LogReadStateChanged(ILogger logger, Guid conversationId, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "{Count} conversations marked read in organization {OrganizationId} for account {AccountId}.")]
    private static partial void LogMarkedAllRead(ILogger logger, int count, Guid organizationId, Guid accountId);
}
