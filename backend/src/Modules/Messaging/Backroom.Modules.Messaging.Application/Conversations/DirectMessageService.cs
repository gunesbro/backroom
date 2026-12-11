using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// Opening DMs and group DMs (docs/contracts/phase-2.md, flow 1 "DMs" and "Group DMs"; HTTP <c>POST .../dms</c>). The endpoint has checked the
/// organization membership. One other person opens a <c>dm</c>, two to eight a <c>group_dm</c> (three to nine people with the caller). The same
/// people open the conversation that exists (<c>200</c>): it is found by its <see cref="PairKey"/>, so the order they are named in does not matter.
/// A new one is inserted on the unique key, so two requests that race create one conversation and the loser reads the winner. Creating takes no
/// change number (like creating a channel), writes <c>conversation-created</c> and one <c>conversation-member-added</c> per person to the
/// outbox (ids only) in the same unit of work, and tells each participant's own account group (<c>MembershipChanged</c>), never the organization.
/// </summary>
internal sealed partial class DirectMessageService(
    IConversationStore conversations,
    IOrganizationMembershipCheck organizationMembers,
    DirectMessagesFeature feature,
    ReadStateFeature readState,
    ICellEpoch cellEpoch,
    IOutbox outbox,
    Feed.FeedPending feedPending,
    AfterCommitLiveEvents liveEvents,
    IIdGenerator ids,
    IOrganizationContext context,
    TimeProvider timeProvider,
    Backroom.Modules.Messaging.Application.History.HistoryBoundaries boundaries,
    ILogger<DirectMessageService> logger)
{
    /// <summary>People other than the caller in one DM or group DM (a group DM has at most 9 people, owner decision 7).</summary>
    public const int MaxOthers = 8;

    /// <summary>The longest list a request may carry before it is refused without being looked at; duplicates are tolerated up to here.</summary>
    public const int MaxRequestedAccounts = 100;

    public static readonly Error Unavailable =
        Error.NotFound("messaging.direct_messages_unavailable", "Direct messages are not available yet.");

    /// <summary>Rounds of lookup and insert a request makes while others open or leave the same group; more than a few would need a loop of conflicting leaves.</summary>
    private const int MaxAttempts = 3;

    public static readonly Error Busy =
        Error.Conflict("messaging.dm_busy", "The conversation is changing; try again.");

    public static readonly Error Invalid =
        Error.Validation("messaging.dm_invalid", "Name 1 to 8 other active members of the organization, not yourself.");

    public async Task<Result<DirectMessageOpened>> OpenAsync(Guid accountId, IReadOnlyList<Guid>? accountIds, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return Unavailable;
        }

        if (accountIds is null || accountIds.Count == 0 || accountIds.Count > MaxRequestedAccounts)
        {
            return Invalid.WithReason("count");
        }

        if (accountIds.Contains(accountId))
        {
            return Invalid.WithReason("self");
        }

        if (accountIds.Contains(Guid.Empty))
        {
            return Invalid.WithReason("member");
        }

        Guid[] others = [.. accountIds.Distinct().Order()];
        if (others.Length > MaxOthers)
        {
            return Invalid.WithReason("count");
        }

        // Numbers of the read state belong to an epoch; without a confirmed one nothing is written (the answer could not carry them).
        string? epoch = null;
        if (readState.Enabled)
        {
            if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } confirmed)
            {
                return MessageService.EpochUnconfirmed;
            }

            epoch = confirmed.ToString(CultureInfo.InvariantCulture);
        }

        var organizationId = context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");
        if ((await organizationMembers.SelectActiveMembersAsync(others, cancellationToken)).Count != others.Length)
        {
            return Invalid.WithReason("member");
        }

        var kind = others.Length == 1 ? ConversationKinds.Dm : ConversationKinds.GroupDm;
        Guid[] participants = [.. others, accountId];
        var pairKey = PairKey.Of(kind, participants);
        var now = StoredTime.Now(timeProvider);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // The lookup and the caller's membership are one statement: a leave or a conversion that commits meanwhile finds nothing here.
            if (await conversations.GetEntryByPairKeyAsync(organizationId, pairKey, accountId, readState.Enabled, withParticipants: true, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken) is { } existing)
            {
                return new DirectMessageOpened(existing, false, epoch);
            }

            if (attempt == 0)
            {
                if (await ConversationBrakes.CheckNewDirectMessageAsync(conversations, organizationId, accountId, now, cancellationToken) is { } limited)
                {
                    return limited;
                }

                if (await conversations.AnyAtMembershipLimitAsync(organizationId, participants, MembershipService.MaxOpenMemberships, cancellationToken))
                {
                    return MembershipService.MembershipLimit;
                }
            }

            var conversationId = ids.NewId();
            if (!await conversations.AddDirectAsync(new NewDirectConversation(conversationId, organizationId, kind, pairKey, accountId, now), cancellationToken))
            {
                // A concurrent request opened the same conversation first and its commit is visible to the next statement: the next round reads it,
                // or, if a leave took its key meanwhile, creates over it.
                continue;
            }

            await conversations.OpenDirectMembershipsAsync(organizationId, conversationId, participants, now, cancellationToken);
            await outbox.AddAsync(new ConversationCreated(ids.NewId(), organizationId, now, conversationId, kind, accountId), cancellationToken);
            foreach (var participant in participants.Order())
            {
                var addedEventId = ids.NewId();
                if (participant != accountId && kind != ConversationKinds.Dm)
                {
                    // A group DM adds the others (an "added" feed row); opening a 1:1 DM adds nobody.
                    await feedPending.RecordAsync(organizationId, addedEventId, now, cancellationToken);
                }

                await outbox.AddAsync(new ConversationMemberAdded(addedEventId, organizationId, now, conversationId, participant, accountId), cancellationToken);
                liveEvents.Add(new MembershipChangedPayload(organizationId, participant, conversationId, MembershipChangedPayload.Added));
            }

            LogOpened(logger, conversationId, kind, organizationId, accountId, participants.Length);
            return await ReadAsync(organizationId, conversationId, accountId, created: true, epoch, cancellationToken);
        }

        return Busy;
    }

    private async Task<Result<DirectMessageOpened>> ReadAsync(
        Guid organizationId, Guid conversationId, Guid accountId, bool created, string? epoch, CancellationToken cancellationToken)
    {
        // The pair key holds the caller among the participants and a group DM's key is cleared when somebody leaves, so the caller is a member.
        var entry = await conversations.GetEntryAsync(organizationId, conversationId, accountId, readState.Enabled, withParticipants: true, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken)
            ?? throw new InvalidOperationException("The caller holds no membership of the DM their own pair key found.");
        return new DirectMessageOpened(entry, created, epoch);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Conversation {ConversationId} ({Kind}) opened in organization {OrganizationId} by account {AccountId} for {Count} people.")]
    private static partial void LogOpened(ILogger logger, Guid conversationId, string kind, Guid organizationId, Guid accountId, int count);
}
