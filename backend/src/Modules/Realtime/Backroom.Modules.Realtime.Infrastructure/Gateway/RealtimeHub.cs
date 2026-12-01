using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Application.Persistence;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Presence.Contracts;
using Backroom.Modules.Realtime.Infrastructure.Revocation;

namespace Backroom.Modules.Realtime.Infrastructure.Gateway;

/// <summary>
/// The hub at <see cref="RealtimeEndpoints.HubPath"/> (docs/contracts/phase-2.md, "Live events"). Clients only subscribe
/// and unsubscribe; the server sends everything else (<see cref="Contracts.ILiveEventPublisher"/>). A subscription is
/// granted after the same checks as a read: an active member of the organization (which also joins the account's own
/// group) and, for a conversation, read access to it (<c>IConversationReadAccess</c>: an open public channel, or an
/// open conversation the account is a member of). Every refusal for a missing organization, membership or conversation
/// answers the same <c>realtime.not_found</c>, so a client
/// learns nothing about what it may not see. Errors are <see cref="HubException"/>s
/// with a stable code and no internals; anything else the client gets is SignalR's generic failure.
/// </summary>
[Authorize]
internal sealed partial class RealtimeHub(
    ConnectionRegistry registry,
    RevocationChecker revocations,
    DelayedAbort aborts,
    TimeProvider timeProvider,
    IOrganizationMembershipCheck membership,
    IPresenceTracker presence,
    IConversationReadAccess conversations,
    TypingThrottle typing,
    OrganizationContext organization,
    IUnitOfWork unitOfWork,
    IOptions<RealtimeOptions> options,
    ILogger<RealtimeHub> logger) : Hub
{
    public const string NotFound = "realtime.not_found";
    public const string InvalidArgument = "realtime.invalid_argument";
    public const string SubscriptionLimit = "realtime.subscription_limit";
    public const string Unavailable = "realtime.unavailable";
    public const string RateLimited = "realtime.rate_limited";
    public const string TooManyRefusals = "realtime.too_many_refusals";

    /// <summary>This node tracks its limit of connections for presence; the client may try again later (or on another node).</summary>
    public const string PresenceUnavailable = "realtime.presence_unavailable";

    public override async Task OnConnectedAsync()
    {
        if (!AccountUserIdProvider.TryGetAccountId(Context.User, out var accountId))
        {
            Context.Abort();
            return;
        }

        if (registry.TryAdd(Context.ConnectionId, accountId, options.Value.MaxConnectionsPerAccount) is not { } state)
        {
            RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "connection_limit"));
            LogConnectionRefused(logger, accountId);
            Context.Abort();
            return;
        }

        RealtimeTelemetry.Connections.Add(1);

        // What a revocation needs to find this connection. A revocation that arrived between the request's check and the
        // registration is caught here (answered from the cache the check just filled; an unreadable store was refused already).
        if (TokenIdentity.TryRead(Context.User, out var identity))
        {
            state.Bind(identity.SessionId, identity.IssuedAt, Context.Abort);
            if (await revocations.CheckAsync(identity.SessionId, identity.AccountId, identity.IssuedAt, Context.ConnectionAborted) == RevocationVerdict.Revoked)
            {
                // The client finished its handshake before the node registered the connection, so the broadcast did not find it: tell it
                // here, as the broadcast would have, and close it after the grace (on a timer, so this call does not wait), so the notice
                // can leave first. Whatever happens to the notice, the connection is closed.
                try
                {
                    await Clients.Caller.SendAsync(Contracts.LiveEventNames.SessionRevoked, new Contracts.SessionRevokedPayload(Contracts.SessionRevokedPayload.SessionEnded), Context.ConnectionAborted);
                }
#pragma warning disable CA1031 // Any failure to send the notice (the client is gone, the pipe is closed) still ends in closing the connection.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    LogNoticeFailed(logger, exception.GetType().Name);
                }

                aborts.Schedule(Context.Abort);
                return;
            }
        }

        // Presence (docs/contracts/phase-2.md, flow 9): the connection makes the person online; never throws for Valkey.
        await presence.ConnectedAsync(Context.ConnectionId, accountId, Context.ConnectionAborted);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (registry.Remove(Context.ConnectionId) is not { } state)
        {
            return;
        }

        RealtimeTelemetry.Connections.Add(-1);
        await presence.DisconnectedAsync(Context.ConnectionId, CancellationToken.None);

        // SignalR drops the connection from its groups itself; the state only has to stop counting.
        await state.Gate.WaitAsync();
        try
        {
            RealtimeTelemetry.Subscriptions.Add(-state.Count);
            state.Closed = true;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    /// <summary>
    /// Joins the organization's group and the account's own group in it (for per-person events). The account group is
    /// the token's account, never an argument, so it only ever holds that account's connections.
    /// </summary>
    public Task SubscribeOrganization(Guid orgId)
    {
        Require(orgId);
        var accountId = Current().AccountId;
        return SubscribeAsync(
            orgId,
            conversationId: null,
            [GroupNames.Organization(options.Value.CellId, orgId), GroupNames.Account(options.Value.CellId, orgId, accountId)]);
    }

    public Task UnsubscribeOrganization(Guid orgId)
    {
        Require(orgId);
        var accountId = Current().AccountId;
        return UnsubscribeAsync([GroupNames.Organization(options.Value.CellId, orgId), GroupNames.Account(options.Value.CellId, orgId, accountId)]);
    }

    public Task SubscribeConversation(Guid orgId, Guid conversationId)
    {
        ValidateIds(orgId, conversationId);
        return SubscribeAsync(orgId, conversationId, [GroupNames.Conversation(options.Value.CellId, orgId, conversationId)]);
    }

    public Task UnsubscribeConversation(Guid orgId, Guid conversationId)
    {
        ValidateIds(orgId, conversationId);
        return UnsubscribeAsync([GroupNames.Conversation(options.Value.CellId, orgId, conversationId)]);
    }

    /// <summary>
    /// The client says the person is typing in a conversation (docs/contracts/phase-2.md, flow 2 "Typing"): delivered as
    /// <c>UserTyping</c> to the conversation's group except this connection, never stored. The caller must be allowed to post
    /// (<c>IConversationReadAccess.CanPostAsync</c>); every refusal is <see cref="NotFound"/>. With a <paramref name="threadId"/> (Phase 2 step
    /// 12) the caller types in that thread of the conversation: it must be a thread of <paramref name="conversationId"/> the caller may post in
    /// (<c>CanPostInThreadAsync</c>, the parent's rule), and the event goes to the conversation's group with the thread id (a thread has no group
    /// of its own). At most one delivered event per account and conversation (the thread, when given) per
    /// <see cref="RealtimeOptions.TypingInterval"/>; extra calls are dropped silently (the throttle is checked before the access check).
    /// </summary>
    public Task Typing(Guid orgId, Guid conversationId, Guid? threadId) => TypingAsync(orgId, conversationId, threadId);

    /// <summary>
    /// Replaces the connection's watch set (docs/contracts/phase-2.md, "Live events"): the connection joins the presence groups of
    /// <paramref name="accountIds"/> in the organization and leaves those it no longer watches. The caller must be an active member
    /// (else <see cref="NotFound"/>, as for a subscription); people who are not active members there are left out without a word, so the
    /// answer tells nothing about them. At most <see cref="RealtimeOptions.MaxWatchedPerConnection"/> ids; an empty list clears the set.
    /// </summary>
    public Task WatchPresence(Guid orgId, Guid[] accountIds) => WatchPresenceAsync(orgId, accountIds);

    private async Task TypingAsync(Guid orgId, Guid conversationId, Guid? threadId)
    {
        if (!options.Value.TypingEnabled)
        {
            throw new HubException(NotFound);
        }

        ValidateIds(orgId, conversationId);
        if (threadId == Guid.Empty)
        {
            throw new HubException(NotFound);
        }

        // A thread is a conversation of its own: its typing is throttled apart from the parent's.
        var throttleKey = threadId ?? conversationId;
        var state = Current();
        if (typing.IsThrottled(state.AccountId, throttleKey))
        {
            RealtimeTelemetry.DroppedTyping.Add(1);
            return;
        }

        var cancellationToken = Context.ConnectionAborted;
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            // An access check is a database transaction, so checked calls count like subscribe calls: a client that keeps asking is cut off.
            if (!state.TryCountCall(timeProvider.GetUtcNow(), options.Value.SubscribeWindow, options.Value.MaxSubscribeCallsPerWindow))
            {
                RealtimeTelemetry.RejectedTyping.Add(1, new KeyValuePair<string, object?>("reason", "rate_limited"));
                Context.Abort();
                throw new HubException(RateLimited);
            }
        }
        finally
        {
            state.Gate.Release();
        }

        if (!await CheckAccessAsync(state.AccountId, orgId, conversationId, post: true, cancellationToken, threadId))
        {
            RealtimeTelemetry.RejectedTyping.Add(1, new KeyValuePair<string, object?>("reason", "not_found"));
            await state.Gate.WaitAsync(cancellationToken);
            try
            {
                if (state.CountRefusal() >= options.Value.MaxRefusedSubscribesPerConnection)
                {
                    Context.Abort();
                    throw new HubException(TooManyRefusals);
                }
            }
            finally
            {
                state.Gate.Release();
            }

            throw new HubException(NotFound);
        }

        // Another connection of the account may have taken the slot while the check ran.
        if (!typing.TryAcquire(state.AccountId, throttleKey))
        {
            RealtimeTelemetry.DroppedTyping.Add(1);
            return;
        }

        var tag = new KeyValuePair<string, object?>("event", Contracts.LiveEventNames.UserTyping);
        try
        {
            await Clients.OthersInGroup(GroupNames.Conversation(options.Value.CellId, orgId, conversationId))
                .SendAsync(Contracts.LiveEventNames.UserTyping, new Contracts.UserTypingPayload(orgId, conversationId, threadId, state.AccountId), cancellationToken);
            RealtimeTelemetry.Publishes.Add(1, tag);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Typing is best effort: a backplane failure must not fail the call.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            RealtimeTelemetry.PublishFailures.Add(1, tag, new KeyValuePair<string, object?>("reason", "error"));
            LogTypingFailed(logger, exception.GetType().Name, orgId);
        }
    }

    private async Task WatchPresenceAsync(Guid orgId, Guid[] accountIds)
    {
        if (!presence.Enabled)
        {
            throw new HubException(NotFound);
        }

        if (!presence.IsTracking(Context.ConnectionId))
        {
            RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "presence_unavailable"));
            throw new HubException(PresenceUnavailable);
        }

        Require(orgId);
        if (accountIds is null || accountIds.Length > options.Value.MaxWatchedPerConnection || accountIds.Contains(Guid.Empty))
        {
            throw new HubException(InvalidArgument);
        }

        var state = Current();
        var cancellationToken = Context.ConnectionAborted;
        IReadOnlyList<Guid> members;
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (state.Closed)
            {
                throw new HubException(Unavailable);
            }

            // A watch counts as a subscribe call: one call joins up to 200 groups.
            if (!state.TryCountCall(timeProvider.GetUtcNow(), options.Value.SubscribeWindow, options.Value.MaxSubscribeCallsPerWindow))
            {
                RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "rate_limited"));
                Context.Abort();
                throw new HubException(RateLimited);
            }

            if (await WatchableAsync(state.AccountId, orgId, [.. accountIds.Distinct()], cancellationToken) is not { } watchable)
            {
                RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "not_found"));
                if (state.CountRefusal() >= options.Value.MaxRefusedSubscribesPerConnection)
                {
                    Context.Abort();
                    throw new HubException(TooManyRefusals);
                }

                throw new HubException(NotFound);
            }

            members = watchable;
            var cellId = options.Value.CellId;
            var wanted = members.Select(accountId => GroupNames.Presence(cellId, orgId, accountId)).ToHashSet(StringComparer.Ordinal);
            foreach (var group in state.Watched.Where(group => !wanted.Contains(group)).ToList())
            {
                state.Remove(group);
                RealtimeTelemetry.Subscriptions.Add(-1);
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, cancellationToken);
            }

            var joining = wanted.Where(group => !state.Contains(group)).ToList();
            if (state.Count + joining.Count > options.Value.MaxSubscriptionsPerConnection)
            {
                RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "subscription_limit"));
                throw new HubException(SubscriptionLimit);
            }

            foreach (var group in joining)
            {
                state.AddWatched(group, orgId);
                try
                {
                    await Groups.AddToGroupAsync(Context.ConnectionId, group, cancellationToken);
                }
                catch
                {
                    state.Remove(group);
                    throw;
                }

                RealtimeTelemetry.Subscriptions.Add(1);
            }
        }
        finally
        {
            state.Gate.Release();
        }

        // Their changes now reach this organization's presence groups (never throws for Valkey).
        await presence.WatchAsync(Context.ConnectionId, orgId, members, cancellationToken);
    }

    /// <summary>
    /// The client's report of input (<c>active</c>) or of 10 minutes without it (<c>idle</c>), at most one per
    /// <see cref="RealtimeOptions.ActivityInterval"/>; extra reports are dropped, so a client sends the latest state when it may.
    /// </summary>
    public Task ReportActivity(string state)
    {
        if (!presence.Enabled)
        {
            throw new HubException(NotFound);
        }

        var active = state switch
        {
            "active" => true,
            "idle" => false,
            _ => throw new HubException(InvalidArgument),
        };
        if (!Current().TryCountActivity(timeProvider.GetUtcNow(), options.Value.ActivityInterval))
        {
            RealtimeTelemetry.DroppedActivity.Add(1);
            return Task.CompletedTask;
        }

        return presence.ActivityAsync(Context.ConnectionId, active, Context.ConnectionAborted);
    }

    /// <summary>
    /// The groups other than presence groups one connection may join: the limit less a full watch set when the limit is more than
    /// twice the watch set (600 less 200 by default), else the whole limit (small limits in tests and constrained deployments).
    /// </summary>
    internal static int SubscriptionShare(RealtimeOptions limits) =>
        limits.MaxSubscriptionsPerConnection > 2 * limits.MaxWatchedPerConnection
            ? limits.MaxSubscriptionsPerConnection - limits.MaxWatchedPerConnection
            : limits.MaxSubscriptionsPerConnection;

    private static void Require(Guid id)
    {
        if (id == Guid.Empty)
        {
            throw new HubException(InvalidArgument);
        }
    }

    private static void ValidateIds(Guid organizationId, Guid conversationId)
    {
        if (organizationId == Guid.Empty || conversationId == Guid.Empty)
        {
            throw new HubException(InvalidArgument);
        }
    }

    private async Task SubscribeAsync(Guid organizationId, Guid? conversationId, string[] groups)
    {
        var state = Current();
        var cancellationToken = Context.ConnectionAborted;

        // The gate is held from the check to the join, so a removal that follows a membership's end cannot slip between them.
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            if (state.Closed)
            {
                throw new HubException(Unavailable);
            }

            // Every subscribe call counts, a repeat too: a client that keeps asking is cut off.
            if (!state.TryCountCall(timeProvider.GetUtcNow(), options.Value.SubscribeWindow, options.Value.MaxSubscribeCallsPerWindow))
            {
                RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "rate_limited"));
                Context.Abort();
                throw new HubException(RateLimited);
            }

            var missing = Array.FindAll(groups, group => !state.Contains(group));
            if (missing.Length == 0)
            {
                return;
            }

            // Presence groups have their own share of the limit, so a full sidebar never blocks watching and a full watch set never
            // blocks a conversation: with the defaults 400 conversation, organization and account groups plus 200 presence groups.
            if (state.Count - state.Watched.Count + missing.Length > SubscriptionShare(options.Value))
            {
                RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "subscription_limit"));
                throw new HubException(SubscriptionLimit);
            }

            if (!await CheckAccessAsync(state.AccountId, organizationId, conversationId, post: false, cancellationToken))
            {
                RealtimeTelemetry.RejectedSubscriptions.Add(1, new KeyValuePair<string, object?>("reason", "not_found"));
                if (state.CountRefusal() >= options.Value.MaxRefusedSubscribesPerConnection)
                {
                    Context.Abort();
                    throw new HubException(TooManyRefusals);
                }

                throw new HubException(NotFound);
            }

            // All or nothing: when a join fails, the groups this call joined are left again, so an organization
            // subscription never holds the organization group without the account group (or the other way round).
            var joined = new List<string>(missing.Length);
            try
            {
                foreach (var group in missing)
                {
                    state.Add(group, organizationId);
                    joined.Add(group);
                    await Groups.AddToGroupAsync(Context.ConnectionId, group, cancellationToken);
                    RealtimeTelemetry.Subscriptions.Add(1);
                }
            }
            catch
            {
                await LeaveAfterFailureAsync(state, joined);
                throw;
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task UnsubscribeAsync(string[] groups)
    {
        var state = Current();
        await state.Gate.WaitAsync(Context.ConnectionAborted);
        try
        {
            foreach (var group in groups)
            {
                if (state.Remove(group))
                {
                    RealtimeTelemetry.Subscriptions.Add(-1);
                    await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, Context.ConnectionAborted);
                }
            }
        }
        finally
        {
            state.Gate.Release();
        }
    }

    // Under the gate. The last group may or may not have been joined when its join failed, so every group is left
    // (leaving one that was never joined is harmless); a group that cannot be left ends with the connection.
    private async Task LeaveAfterFailureAsync(ConnectionState state, List<string> joined)
    {
        for (var i = 0; i < joined.Count; i++)
        {
            var group = joined[i];
            state.Remove(group);
            if (i < joined.Count - 1)
            {
                RealtimeTelemetry.Subscriptions.Add(-1);
            }

            try
            {
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, group, CancellationToken.None);
            }
#pragma warning disable CA1031 // The join's failure is what the caller gets; a group that cannot be left goes with the connection.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogRollbackFailed(logger, exception.GetType().Name);
                Context.Abort();
                return;
            }
        }
    }

    private ConnectionState Current() =>
        registry.Find(Context.ConnectionId) ?? throw new HubException(Unavailable);

    // The organization comes from the argument, and is accepted only after the membership check, like a request's route
    // value; row-level security limits everything the transaction reads to it.
    private async Task<bool> CheckAccessAsync(Guid accountId, Guid organizationId, Guid? conversationId, bool post, CancellationToken cancellationToken, Guid? threadId = null)
    {
        try
        {
            organization.Enter(organizationId);
            await unitOfWork.BeginAsync(cancellationToken);
            var allowed = await membership.IsActiveMemberAsync(accountId, cancellationToken)
                && (conversationId is not { } conversation
                    || await (threadId is { } thread
                        ? conversations.CanPostInThreadAsync(organizationId, conversation, thread, accountId, cancellationToken)
                        : post
                            ? conversations.CanPostAsync(organizationId, conversation, accountId, cancellationToken)
                            : conversations.CanReadAsync(organizationId, conversation, accountId, cancellationToken)));
            await unitOfWork.CommitAsync(cancellationToken);
            return allowed;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // The client gets a stable code; the cause (database down, bad state) goes to the log.
        catch (Exception exception) when (exception is not HubException)
#pragma warning restore CA1031
        {
            LogCheckFailed(logger, exception.GetType().Name, organizationId);
            throw new HubException(Unavailable);
        }
    }

    // The people the caller may watch in the organization: those that are active members there, in the same transaction as the
    // caller's own membership check; null when the caller is not an active member.
    private async Task<IReadOnlyList<Guid>?> WatchableAsync(Guid accountId, Guid organizationId, IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        try
        {
            organization.Enter(organizationId);
            await unitOfWork.BeginAsync(cancellationToken);
            IReadOnlyList<Guid>? watchable = null;
            if (await membership.IsActiveMemberAsync(accountId, cancellationToken))
            {
                watchable = await membership.SelectActiveMembersAsync(accountIds, cancellationToken);
            }

            await unitOfWork.CommitAsync(cancellationToken);
            return watchable;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // The client gets a stable code; the cause (database down, bad state) goes to the log.
        catch (Exception exception) when (exception is not HubException)
#pragma warning restore CA1031
        {
            LogCheckFailed(logger, exception.GetType().Name, organizationId);
            throw new HubException(Unavailable);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "A hub connection of account {AccountId} was refused: too many connections.")]
    private static partial void LogConnectionRefused(ILogger logger, Guid accountId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Telling a connection that its session was revoked failed ({ExceptionType}); it is closed anyway.")]
    private static partial void LogNoticeFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 4, Level = LogLevel.Error, Message = "Leaving the groups of a failed subscription failed ({ExceptionType}); the connection is closed.")]
    private static partial void LogRollbackFailed(ILogger logger, string exceptionType);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "Sending a typing event failed ({ExceptionType}) in organization {OrganizationId}.")]
    private static partial void LogTypingFailed(ILogger logger, string exceptionType, Guid organizationId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "The subscription check failed ({ExceptionType}) in organization {OrganizationId}.")]
    private static partial void LogCheckFailed(ILogger logger, string exceptionType, Guid organizationId);
}
