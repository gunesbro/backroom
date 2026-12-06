using Microsoft.Extensions.Logging;
using Backroom.Modules.Messaging.Application.Polls;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Live;

/// <summary>
/// Live events of the current request, held until its unit of work has committed (docs/contracts/phase-1.md, flow 4,
/// step 4). The endpoint's filter calls <see cref="FlushAsync"/> after the commit; a request that fails or rolls back
/// never flushes, so nothing is announced that was not stored. A failure to publish is logged with ids only and
/// never reaches the caller: the client has its answer, and catches up with a read.
/// </summary>
internal sealed partial class AfterCommitLiveEvents(ILiveEventPublisher publisher, PollChangeCoalescer pollCoalescer, ILogger<AfterCommitLiveEvents> logger)
{
    private readonly List<MessagePostedV2Payload> _messagesV2 = [];
    private readonly List<ChannelCreatedPayload> _channels = [];
    private readonly List<(Guid OrgId, Guid ConversationId, Guid AccountId)> _removals = [];
    private readonly List<ConversationUpdatedPayload> _conversations = [];
    private readonly List<MembershipChangedPayload> _memberships = [];
    private readonly List<MessageEditedPayload> _edited = [];
    private readonly List<MessageDeletedPayload> _deleted = [];
    private readonly List<ReactionsChangedPayload> _reactions = [];
    private readonly List<PinChangedPayload> _pins = [];
    private readonly List<PollChangedPayload> _polls = [];
    private readonly List<ThreadSummaryChangedPayload> _threadSummaries = [];
    private readonly List<ReadStateChangedPayload> _readStates = [];
    private readonly List<ReadStatesResetPayload> _resets = [];
    private readonly List<ConversationPrefsChangedPayload> _prefs = [];
    private readonly List<SidebarSectionsChangedPayload> _sections = [];
    private readonly List<SavedChangedPayload> _saved = [];
    private readonly List<ScheduledChangedPayload> _scheduled = [];
    private readonly List<(Guid Recipient, SeenChangedPayload Payload)> _seen = [];

    public void Add(MessagePostedV2Payload payload) => _messagesV2.Add(payload);

    public void Add(ChannelCreatedPayload payload) => _channels.Add(payload);

    /// <summary>
    /// The account's membership of the conversation ended: after the commit, its connections leave the conversation's live
    /// group on every node (docs/contracts/phase-2.md, "Live events", removal). The outbox event repeats it durably.
    /// </summary>
    public void Add(ConversationUpdatedPayload payload) => _conversations.Add(payload);

    public void Add(MembershipChangedPayload payload) => _memberships.Add(payload);

    public void Add(MessageEditedPayload payload) => _edited.Add(payload);

    public void Add(MessageDeletedPayload payload) => _deleted.Add(payload);

    public void Add(ReactionsChangedPayload payload) => _reactions.Add(payload);

    public void Add(PinChangedPayload payload) => _pins.Add(payload);

    public void Add(PollChangedPayload payload) => _polls.Add(payload);

    public void Add(ThreadSummaryChangedPayload payload) => _threadSummaries.Add(payload);

    /// <summary>To the person's own account group.</summary>
    public void Add(ReadStateChangedPayload payload) => _readStates.Add(payload);

    /// <summary>To the person's own account group: everything was marked read.</summary>
    public void Add(ReadStatesResetPayload payload) => _resets.Add(payload);

    /// <summary>To the person's own account group: their prefs of a conversation changed (their other devices adopt it).</summary>
    public void Add(ConversationPrefsChangedPayload payload) => _prefs.Add(payload);

    /// <summary>To the person's own account group: their sidebar sections changed (clients refetch them).</summary>
    public void Add(SidebarSectionsChangedPayload payload) => _sections.Add(payload);

    /// <summary>To the person's own account group: their saved messages or a reminder changed (ids only).</summary>
    public void Add(SavedChangedPayload payload) => _saved.Add(payload);
    /// <summary>To the person's own account group: their scheduled messages changed (clients refetch them).</summary>
    public void Add(ScheduledChangedPayload payload) => _scheduled.Add(payload);

    /// <summary>To the account group of <paramref name="recipientAccountId"/> only: an author whose messages the reader newly saw.</summary>
    public void AddSeen(Guid recipientAccountId, SeenChangedPayload payload) => _seen.Add((recipientAccountId, payload));

    public void AddRemoval(Guid orgId, Guid conversationId, Guid accountId) => _removals.Add((orgId, conversationId, accountId));

    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var messagesV2 = _messagesV2.ToArray();
        var channels = _channels.ToArray();
        var removals = _removals.ToArray();
        var conversations = _conversations.ToArray();
        var memberships = _memberships.ToArray();
        var edited = _edited.ToArray();
        var deleted = _deleted.ToArray();
        var reactions = _reactions.ToArray();
        var pins = _pins.ToArray();
        var polls = _polls.ToArray();
        var threadSummaries = _threadSummaries.ToArray();
        var readStates = _readStates.ToArray();
        var resets = _resets.ToArray();
        var seen = _seen.ToArray();
        var prefs = _prefs.ToArray();
        var sections = _sections.ToArray();
        var saved = _saved.ToArray();
        var scheduled = _scheduled.ToArray();
        _messagesV2.Clear();
        _channels.Clear();
        _removals.Clear();
        _conversations.Clear();
        _memberships.Clear();
        _edited.Clear();
        _deleted.Clear();
        _reactions.Clear();
        _pins.Clear();
        _polls.Clear();
        _threadSummaries.Clear();
        _readStates.Clear();
        _resets.Clear();
        _seen.Clear();
        _prefs.Clear();
        _sections.Clear();
        _saved.Clear();
        _scheduled.Clear();

        // Removals first: a removed account must not get what follows.
        foreach (var (orgId, conversationId, accountId) in removals)
        {
            try
            {
                await publisher.RemoveFromConversationAsync(orgId, conversationId, accountId, cancellationToken);
            }
#pragma warning disable CA1031 // Best effort: the consumer of the durable event repeats it.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogRemovalFailed(logger, exception.GetType().Name, orgId, conversationId);
            }
        }

        foreach (var channel in channels)
        {
            try
            {
                await publisher.PublishAsync(channel, cancellationToken);
            }
#pragma warning disable CA1031 // A live event is best effort: whatever the publisher throws must not fail the request.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogChannelCreatedFailed(logger, exception.GetType().Name, channel.OrgId, channel.Channel.Id);
            }
        }

        foreach (var message in messagesV2)
        {
            try
            {
                await publisher.PublishAsync(message, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogMessagePostedFailed(logger, exception.GetType().Name, message.OrgId, message.ConversationId, message.Message.Id);
            }
        }

        foreach (var summary in threadSummaries)
        {
            try
            {
                await publisher.PublishAsync(summary, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ThreadSummaryChanged, exception.GetType().Name, summary.OrgId, summary.ConversationId);
            }
        }

        foreach (var conversation in conversations)
        {
            try
            {
                await publisher.PublishAsync(conversation, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ConversationUpdated, exception.GetType().Name, conversation.OrgId, conversation.ConversationId);
            }
        }

        foreach (var message in edited)
        {
            try
            {
                await publisher.PublishAsync(message, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.MessageEdited, exception.GetType().Name, message.OrgId, message.ConversationId);
            }
        }

        foreach (var message in deleted)
        {
            try
            {
                await publisher.PublishAsync(message, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.MessageDeleted, exception.GetType().Name, message.OrgId, message.ConversationId);
            }
        }

        foreach (var reaction in reactions)
        {
            try
            {
                await publisher.PublishAsync(reaction, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ReactionsChanged, exception.GetType().Name, reaction.OrgId, reaction.ConversationId);
            }
        }

        foreach (var pin in pins)
        {
            try
            {
                await publisher.PublishAsync(pin, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.PinChanged, exception.GetType().Name, pin.OrgId, pin.ConversationId);
            }
        }

        foreach (var poll in polls)
        {
            try
            {
                await pollCoalescer.SubmitAsync(poll, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.PollChanged, exception.GetType().Name, poll.OrgId, poll.ConversationId);
            }
        }

        // To the person's own account group: one publish per changed conversation (mark all read sends one ReadStatesReset instead).
        foreach (var readState in readStates)
        {
            try
            {
                await publisher.PublishAsync(readState, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ReadStateChanged, exception.GetType().Name, readState.OrgId, readState.ConversationId);
            }
        }

        foreach (var reset in resets)
        {
            try
            {
                await publisher.PublishAsync(reset, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ReadStatesReset, exception.GetType().Name, reset.OrgId, Guid.Empty);
            }
        }

        // To the person's own account group only: their other devices follow their prefs and sections.
        foreach (var change in prefs)
        {
            try
            {
                await publisher.PublishAsync(change, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ConversationPrefsChanged, exception.GetType().Name, change.OrgId, change.ConversationId);
            }
        }

        foreach (var change in sections)
        {
            try
            {
                await publisher.PublishAsync(change, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.SidebarSectionsChanged, exception.GetType().Name, change.OrgId, Guid.Empty);
            }
        }

        foreach (var change in saved)
        {
            try
            {
                await publisher.PublishAsync(change, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.SavedChanged, exception.GetType().Name, change.OrgId, Guid.Empty);
            }
        }

        foreach (var change in scheduled)
        {
            try
            {
                await publisher.PublishAsync(change, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.ScheduledChanged, exception.GetType().Name, change.OrgId, Guid.Empty);
            }
        }

        // To each affected author's account group, never to the conversation's group (docs/contracts/phase-2.md, flow 2 "Seen").
        foreach (var (recipient, payload) in seen)
        {
            try
            {
                await publisher.PublishAsync(recipient, payload, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.SeenChanged, exception.GetType().Name, payload.OrgId, payload.ConversationId);
            }
        }

        // To each person's own account group: one publish per person, at most the people of one request.
        foreach (var membership in memberships)
        {
            try
            {
                await publisher.PublishAsync(membership, cancellationToken);
            }
#pragma warning disable CA1031 // See above.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogConversationEventFailed(logger, LiveEventNames.MembershipChanged, exception.GetType().Name, membership.OrgId, membership.ConversationId);
            }
        }
    }

    // The exception type only: its message could carry the payload.
    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "Publishing the live event ChannelCreated failed ({ExceptionType}) in organization {OrganizationId}, channel {ChannelId}.")]
    private static partial void LogChannelCreatedFailed(ILogger logger, string exceptionType, Guid organizationId, Guid channelId);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Publishing the live event MessagePosted failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}, message {MessageId}.")]
    private static partial void LogMessagePostedFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId, Guid messageId);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Removing a member from the live group failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogRemovalFailed(ILogger logger, string exceptionType, Guid organizationId, Guid conversationId);

    [LoggerMessage(EventId = 4, Level = LogLevel.Warning, Message = "Publishing the live event {EventName} failed ({ExceptionType}) in organization {OrganizationId}, conversation {ConversationId}.")]
    private static partial void LogConversationEventFailed(ILogger logger, string eventName, string exceptionType, Guid organizationId, Guid conversationId);
}
