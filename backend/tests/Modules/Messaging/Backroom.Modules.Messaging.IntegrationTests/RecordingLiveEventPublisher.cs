using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Records what is published. <see cref="OnPublish"/> runs first, and <see cref="Fail"/> makes the publish throw.</summary>
internal sealed class RecordingLiveEventPublisher : ILiveEventPublisher
{
    private readonly Lock _lock = new();
    private readonly List<MessagePostedV2Payload> _messages = [];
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

    public bool Fail { get; set; }

    /// <summary>Called at publish time, for checks about what was committed by then.</summary>
    public Func<Task>? OnPublish { get; set; }

    public IReadOnlyList<MessagePostedV2Payload> Messages
    {
        get
        {
            lock (_lock)
            {
                return [.. _messages];
            }
        }
    }

    public IReadOnlyList<ChannelCreatedPayload> Channels
    {
        get
        {
            lock (_lock)
            {
                return [.. _channels];
            }
        }
    }

    public async Task PublishAsync(MessagePostedV2Payload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _messages.Add(payload);
        }
    }

    public async Task PublishAsync(ChannelCreatedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _channels.Add(payload);
        }
    }

    public IReadOnlyList<ConversationUpdatedPayload> Conversations
    {
        get
        {
            lock (_lock)
            {
                return [.. _conversations];
            }
        }
    }

    public IReadOnlyList<MembershipChangedPayload> Memberships
    {
        get
        {
            lock (_lock)
            {
                return [.. _memberships];
            }
        }
    }

    public async Task PublishAsync(ConversationUpdatedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _conversations.Add(payload);
        }
    }

    public async Task PublishAsync(MembershipChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _memberships.Add(payload);
        }
    }

    public IReadOnlyList<MessageEditedPayload> Edited
    {
        get
        {
            lock (_lock)
            {
                return [.. _edited];
            }
        }
    }

    public IReadOnlyList<MessageDeletedPayload> Deleted
    {
        get
        {
            lock (_lock)
            {
                return [.. _deleted];
            }
        }
    }

    public async Task PublishAsync(MessageEditedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _edited.Add(payload);
        }
    }

    public IReadOnlyList<ReactionsChangedPayload> Reactions
    {
        get
        {
            lock (_lock)
            {
                return [.. _reactions];
            }
        }
    }

    public IReadOnlyList<PinChangedPayload> Pins
    {
        get
        {
            lock (_lock)
            {
                return [.. _pins];
            }
        }
    }

    public IReadOnlyList<PollChangedPayload> Polls
    {
        get
        {
            lock (_lock)
            {
                return [.. _polls];
            }
        }
    }

    public IReadOnlyList<ThreadSummaryChangedPayload> ThreadSummaries
    {
        get
        {
            lock (_lock)
            {
                return [.. _threadSummaries];
            }
        }
    }

    public async Task PublishAsync(ThreadSummaryChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _threadSummaries.Add(payload);
        }
    }

    public async Task PublishAsync(PollChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _polls.Add(payload);
        }
    }

    public async Task PublishAsync(PinChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _pins.Add(payload);
        }
    }

    public IReadOnlyList<ReadStateChangedPayload> ReadStates
    {
        get
        {
            lock (_lock)
            {
                return [.. _readStates];
            }
        }
    }

    /// <summary>Each <c>SeenChanged</c> with the account whose group it was sent to.</summary>
    public IReadOnlyList<(Guid Recipient, SeenChangedPayload Payload)> Seen
    {
        get
        {
            lock (_lock)
            {
                return [.. _seen];
            }
        }
    }

    public async Task PublishAsync(ReadStateChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _readStates.Add(payload);
        }
    }

    public IReadOnlyList<ReadStatesResetPayload> Resets
    {
        get
        {
            lock (_lock)
            {
                return [.. _resets];
            }
        }
    }

    public async Task PublishAsync(ReadStatesResetPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _resets.Add(payload);
        }
    }

    public IReadOnlyList<ConversationPrefsChangedPayload> PrefsChanges
    {
        get
        {
            lock (_lock)
            {
                return [.. _prefs];
            }
        }
    }

    public IReadOnlyList<SidebarSectionsChangedPayload> SectionChanges
    {
        get
        {
            lock (_lock)
            {
                return [.. _sections];
            }
        }
    }

    public async Task PublishAsync(ConversationPrefsChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _prefs.Add(payload);
        }
    }

    public IReadOnlyList<SavedChangedPayload> SavedChanges
    {
        get
        {
            lock (_lock)
            {
                return [.. _saved];
            }
        }
    }

    public async Task PublishAsync(SavedChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _saved.Add(payload);
        }
    }

    public async Task PublishAsync(SidebarSectionsChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _sections.Add(payload);
        }
    }

    public IReadOnlyList<ScheduledChangedPayload> ScheduledChanges
    {
        get
        {
            lock (_lock)
            {
                return [.. _scheduled];
            }
        }
    }

    public async Task PublishAsync(ScheduledChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _scheduled.Add(payload);
        }
    }

    public async Task PublishAsync(Guid recipientAccountId, SeenChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _seen.Add((recipientAccountId, payload));
        }
    }

    public async Task PublishAsync(ReactionsChangedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _reactions.Add(payload);
        }
    }

    public async Task PublishAsync(MessageDeletedPayload payload, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _deleted.Add(payload);
        }
    }

    /// <summary>Messaging publishes no presence; recorded nowhere.</summary>
    public Task PublishAsync(PresenceChangedPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task PublishAsync(NotificationRequestedPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    private readonly List<ActivityAddedPayload> _activity = [];

    public IReadOnlyList<ActivityAddedPayload> Activity
    {
        get
        {
            lock (_lock)
            {
                return [.. _activity];
            }
        }
    }

    public Task PublishAsync(ActivityAddedPayload payload, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _activity.Add(payload);
        }

        return Task.CompletedTask;
    }

    public Task PublishAsync(FileRejectedPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task PublishAsync(FileReadyPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task PublishAsync(HistoryBoundaryChangedPayload payload, CancellationToken cancellationToken) => Task.CompletedTask;

    public IReadOnlyList<(Guid OrgId, Guid ConversationId, Guid AccountId)> Removals
    {
        get
        {
            lock (_lock)
            {
                return [.. _removals];
            }
        }
    }

    public async Task RemoveFromConversationAsync(Guid orgId, Guid conversationId, Guid accountId, CancellationToken cancellationToken)
    {
        await BeforeAsync();
        lock (_lock)
        {
            _removals.Add((orgId, conversationId, accountId));
        }
    }

    private async Task BeforeAsync()
    {
        if (OnPublish is { } hook)
        {
            await hook();
        }

        if (Fail)
        {
            throw new InvalidOperationException("The publisher is down.");
        }
    }
}
