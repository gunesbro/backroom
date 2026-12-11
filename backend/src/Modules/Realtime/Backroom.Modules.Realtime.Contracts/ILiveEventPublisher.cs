namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// Publishes live events (docs/contracts/phase-2.md, "Live events") to the clients subscribed to a group.
/// Modules call it <b>after</b> their unit of work has committed, never inside the transaction, and a failure here
/// must never fail the request that caused the event: live events can be lost, and clients catch up with a read
/// after reconnecting. Implementations carry the payload to Valkey and the SignalR gateway; they never log it.
/// </summary>
public interface ILiveEventPublisher
{
    /// <summary>Sends <c>MessagePosted.v2</c> to the conversation's group.</summary>
    Task PublishAsync(MessagePostedV2Payload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>MessageEdited</c> to the conversation's group.</summary>
    Task PublishAsync(MessageEditedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>MessageDeleted</c> to the conversation's group.</summary>
    Task PublishAsync(MessageDeletedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ReactionsChanged</c> to the conversation's group.</summary>
    Task PublishAsync(ReactionsChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>PinChanged</c> to the conversation's group.</summary>
    Task PublishAsync(PinChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>PollChanged</c> to the conversation's group.</summary>
    Task PublishAsync(PollChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ThreadSummaryChanged</c> to the group of the conversation the thread's root is in.</summary>
    Task PublishAsync(ThreadSummaryChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ReadStateChanged</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(ReadStateChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ReadStatesReset</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(ReadStatesResetPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ConversationPrefsChanged</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(ConversationPrefsChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>SidebarSectionsChanged</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(SidebarSectionsChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>SavedChanged</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(SavedChangedPayload payload, CancellationToken cancellationToken);
    /// <summary>Sends <c>ScheduledChanged</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(ScheduledChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>
    /// Sends <c>SeenChanged</c> to the account group of <paramref name="recipientAccountId"/> (an author whose messages were seen) and to
    /// nobody else; the payload's own <c>accountId</c> is the reader.
    /// </summary>
    Task PublishAsync(Guid recipientAccountId, SeenChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ChannelCreated</c> to the organization's group.</summary>
    Task PublishAsync(ChannelCreatedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>PresenceChanged</c> to the person's presence group in the payload's organization.</summary>
    Task PublishAsync(PresenceChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>
    /// Sends <c>NotificationRequested</c> to the recipient's own account group in the payload's organization and to nobody else
    /// (only the hub adds connections to that group, and only those whose token names the account).
    /// </summary>
    Task PublishAsync(NotificationRequestedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ActivityAdded</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(ActivityAddedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>ConversationUpdated</c> to the conversation's group (its subscribed readers only).</summary>
    Task PublishAsync(ConversationUpdatedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>MembershipChanged</c> to the account group of the payload's account and to nobody else.</summary>
    Task PublishAsync(MembershipChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>HistoryBoundaryChanged</c> to the organization's group (no message content).</summary>
    Task PublishAsync(HistoryBoundaryChangedPayload payload, CancellationToken cancellationToken);

    /// <summary>
    /// Sends <c>FileRejected</c> to the uploader's own account group in the payload's organization and to nobody else (ids and a
    /// reason code only; the group is joined only by connections whose token names the account).
    /// </summary>
    Task PublishAsync(FileRejectedPayload payload, CancellationToken cancellationToken);

    /// <summary>Sends <c>FileReady</c> to the uploader's own account group in the payload's organization and to nobody else (ids, status and kind only).</summary>
    Task PublishAsync(FileReadyPayload payload, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the account's connections out of the conversation's group on every node, after the commit that ended its
    /// membership. Best effort and bounded like a publish (it never throws): the durable path is Realtime's consumer of
    /// <c>messaging.conversation-member-removed.v1</c>, which repeats it; removing twice is harmless.
    /// </summary>
    Task RemoveFromConversationAsync(Guid orgId, Guid conversationId, Guid accountId, CancellationToken cancellationToken);
}
