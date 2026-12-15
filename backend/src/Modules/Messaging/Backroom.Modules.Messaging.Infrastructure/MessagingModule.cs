using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Messaging.Application.Attachments;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Forwarding;
using Backroom.Modules.Messaging.Application.History;
using Backroom.Modules.Notifications.Contracts;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Presence.Contracts;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Channels;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.Polls;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Application.Scheduled;
using Backroom.Modules.Messaging.Application.Sidebar;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

public static class MessagingModule
{
    /// <summary>The flag that turns the activity feed on (docs/contracts/phase-2.md, "Server details (step 13)"); the worker registers the feed writer only with it.</summary>
    public const string ActivityFeedFlag = ActivityFeed.Flag;

    /// <summary>The flag that turns forwarding on (docs/contracts/phase-2.md, "Server details (step 16)"); the worker refreshes copies only with it.</summary>
    public const string ForwardingFlag = ForwardingFeature.Flag;

    /// <summary>The flag that turns scheduled messages on (docs/contracts/phase-2.md, "Server details (step 18)"); the worker dispatches them only with it.</summary>
    public const string ScheduledMessagesFlag = ScheduledMessagesFeature.Flag;

    /// <summary>The flag that turns polls on (docs/contracts/phase-2.md, "Server details (step 19, polls)"); the worker announces a poll the closing job closed only with it. The closing job itself runs whatever the flag says.</summary>
    public const string PollsFlag = PollsFeature.Flag;

    /// <summary>The flag that turns attachments on (docs/contracts/phase-2.md, "Server details (step 22)"); needs <c>Features:Files</c> on the same host; the worker removes a deleted file from its message only with it.</summary>
    public const string AttachmentsFlag = AttachmentsFeature.Flag;

    /// <summary>The module's organization-scoped schema, for the migrator.</summary>
    public static IServiceCollection AddMessagingDatabase(this IServiceCollection services) =>
        services.AddModuleDbContext<MessagingDbContext>(MessagingDbContext.Schema, organizationScoped: true);

    /// <summary>
    /// Conversations (public and private channels, memberships) and plain-text messages. Needs the database session, Organization's <c>IMemberNames</c> (<c>AddOrganization</c>), Realtime's <c>ILiveEventPublisher</c>
    /// (<c>AddRealtime</c>) and the cell's <c>ICellEpoch</c> (<c>AddCellEpochFence</c>). The worker's relay publishes this module's outbox (only where the host runs <c>AddOutboxRelay</c>).
    /// </summary>
    public static IServiceCollection AddMessaging(this IServiceCollection services)
    {
        services.AddMessagingDatabase();
        services.AddOutbox();
        services.Configure<OutboxRelayOptions>(options =>
        {
            if (!options.Schemas.Contains(MessagingDbContext.Schema, StringComparer.Ordinal))
            {
                options.Schemas.Add(MessagingDbContext.Schema);
            }
        });
        services.TryAddSingleton(TimeProvider.System);
        // Monotonic within the process, so messages sent in the same millisecond keep their order by id.
        services.TryAddSingleton<IIdGenerator>(provider => new UuidV7IdGenerator(provider.GetRequiredService<TimeProvider>()));
        // Read once: a flag changes with a deployment, not while the host runs.
        services.TryAddSingleton(provider => new MemberRemoval(bool.TryParse(provider.GetRequiredService<IConfiguration>()[MemberRemoval.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new RichText(bool.TryParse(provider.GetRequiredService<IConfiguration>()[RichText.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new MessageEdit(bool.TryParse(provider.GetRequiredService<IConfiguration>()[MessageEdit.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new MessageReply(bool.TryParse(provider.GetRequiredService<IConfiguration>()[MessageReply.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new MessageReactions(bool.TryParse(provider.GetRequiredService<IConfiguration>()[MessageReactions.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new MessagePins(bool.TryParse(provider.GetRequiredService<IConfiguration>()[MessagePins.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new ReadStateFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[ReadStateFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new ThreadsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[ThreadsFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new DirectMessagesFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[DirectMessagesFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new ActivityFeed(bool.TryParse(provider.GetRequiredService<IConfiguration>()[ActivityFeed.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new ForwardingFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[ForwardingFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new SidebarPrefsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[SidebarPrefsFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new SavedItemsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[SavedItemsFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new PollsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[PollsFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new ScheduledMessagesFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[ScheduledMessagesFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new PlanLimitsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[PlanLimitsFeature.Flag], out var enabled) && enabled));
        services.TryAddSingleton(provider => new AttachmentsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[AttachmentsFeature.Flag], out var enabled) && enabled));
        // Files replaces this fallback when it is registered (AddFiles); with attachments off it is never called.
        services.TryAddScoped<IFileAttachments, UnavailableFileAttachments>();
        services.TryAddScoped<MessageAttachments>();
        services.TryAddSingleton<HistoryBoundaryCache>();
        services.TryAddScoped<IHistoryBoundaryStore, HistoryBoundaryStore>();
        services.TryAddScoped<HistoryBoundaries>();
        services.TryAddScoped<IFeedStore, FeedStore>();
        services.TryAddScoped<IScheduledStore, ScheduledStore>();
        services.TryAddScoped<IAccountTimeZones, NoAccountTimeZones>();
        services.TryAddScoped<ISidebarStore, SidebarStore>();
        services.TryAddScoped<IConversationPrefs, ConversationPrefsReader>();
        services.TryAddScoped<ISyncStore, SyncStore>();
        services.TryAddScoped<FeedPending>();
        services.TryAddScoped<IChannelStore, ChannelStore>();
        services.TryAddScoped<IThreadStore, ThreadStore>();
        services.TryAddScoped<IConversationStore, ConversationStore>();
        services.TryAddScoped<IConversationReadAccess, ConversationReadAccess>();
        services.TryAddScoped<IMessageStore, MessageStore>();
        // The saved list shares the message page's statement parts, so one class serves both.
        services.TryAddScoped<ISavedStore>(provider => (MessageStore)provider.GetRequiredService<IMessageStore>());
        services.TryAddScoped<IPollStore, PollStore>();
        services.TryAddSingleton<PollChangeCoalescer>();
        services.TryAddScoped<IReadStateStore, ReadStateStore>();
        services.TryAddScoped<IMessageFileAccess, MessageFileAccess>();
        services.TryAddScoped<IConversationTabStore, ConversationTabStore>();
        services.TryAddScoped<IConversationFileVisibility, ConversationFileVisibility>();
        services.TryAddScoped<LinkTabService>();
        services.TryAddScoped<IMessagePreviews, MessagePreviews>();
        services.TryAddScoped<Backroom.Modules.Messaging.Contracts.IPersonalDataSource, PersonalDataSource>();
        services.TryAddScoped<AfterCommitLiveEvents>();
        services.TryAddScoped<MembershipService>();
        services.TryAddScoped<ChannelService>();
        services.TryAddScoped<ConversationService>();
        services.TryAddScoped<DirectMessageService>();
        services.TryAddScoped<ConversationManagementService>();
        services.TryAddScoped<ReadStateService>();
        services.TryAddScoped<MessageService>();
        services.TryAddScoped<ForwardService>();
        services.TryAddScoped<ThreadService>();
        services.TryAddScoped<SyncService>();
        services.TryAddScoped<SidebarService>();
        services.TryAddScoped<ScheduledMessageSender>();
        services.TryAddScoped<ScheduledMessageService>();
        services.TryAddScoped<RecipientHoursService>();
        return services;
    }

    /// <summary>
    /// Worker role, behind <c>Features:ActivityFeed</c> (the host decides): the feed writer (<c>message-posted</c>, <c>message-edited</c>, the member events and
    /// <c>organization.invitation-accepted</c> → feed rows, <c>feed_pending</c>, <c>messaging.activity-added.v1</c> and the live <c>ActivityAdded</c>) and the
    /// <c>mention_settings</c> projection of <c>notifications.settings-changed</c>. Needs <see cref="AddMessaging"/>.
    /// </summary>
    public static IServiceCollection AddMessagingFeedConsumers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<FeedWriter>();
        AddMessageEditedHandler(services);
        return services
            .AddIntegrationEventHandler<MessagePosted, MessagePostedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<ConversationMemberAdded, MemberAddedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<ConversationMemberRemoved, MemberRemovedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<InvitationAcceptedEvent, InvitationAcceptedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<ReminderDue, ReminderDueFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<SettingsChanged, MentionSettingsHandler>(MessagingDbContext.Schema);
    }

    /// <summary>
    /// Worker role, behind <c>Features:Forwarding</c> (the host decides): copies follow their original (<c>message-edited</c> and <c>message-deleted</c> →
    /// <c>version_seq</c> of each live copy and the live <c>MessageEdited</c> to its conversation). Needs <see cref="AddMessaging"/>.
    /// </summary>
    public static IServiceCollection AddMessagingForwardConsumers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        AddMessageEditedHandler(services);
        return services.AddIntegrationEventHandler<MessageDeleted, MessageDeletedHandler>(MessagingDbContext.Schema);
    }

    /// <summary>
    /// Worker role, behind <c>Features:ScheduledMessages</c> (the host decides): the dispatch job (due rows → <c>messaging.scheduled-message-due.v1</c>, as the maintenance
    /// role) and its consumer, which sends the message as its author. Needs <see cref="AddMessaging"/> and <c>AddMaintenanceJobRunner</c>.
    /// </summary>
    public static IServiceCollection AddMessagingScheduledConsumers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<FeedWriter>();
        services.AddMaintenanceJob<ScheduledDispatchJob>();
        return services.AddIntegrationEventHandler<ScheduledMessageDue, ScheduledMessageDueHandler>(MessagingDbContext.Schema);
    }

    /// <summary>
    /// Worker role, behind <c>Features:Polls</c> (the host decides): <c>messaging.poll-closed.v1</c> → the live <c>PollChanged</c> of a poll the closing job closed.
    /// Needs <see cref="AddMessaging"/>.
    /// </summary>
    public static IServiceCollection AddMessagingPollConsumers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddIntegrationEventHandler<PollClosed, PollClosedHandler>(MessagingDbContext.Schema);
    }

    /// <summary>
    /// Worker role, behind <c>Features:Attachments</c> (the host decides): <c>files.file-deleted.v1</c> → the message that carried the file drops it (change number,
    /// live <c>MessageEdited</c> with the remaining files, its forwarded copies follow); <c>files.thumbnails-ready.v1</c> → the message that carries the file gets the same announcement with its list (<c>hasThumbnail: true</c>). Needs <see cref="AddMessaging"/>.
    /// </summary>
    public static IServiceCollection AddMessagingAttachmentConsumers(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<ForwardedCopyRefresher>();
        services.TryAddScoped<AttachmentChangeAnnouncer>();
        services.AddIntegrationEventHandler<FileThumbnailsReady, FileThumbnailsReadyHandler>(MessagingDbContext.Schema);
        return services.AddIntegrationEventHandler<FileDeleted, FileDeletedHandler>(MessagingDbContext.Schema);
    }

    // One handler for the event in the module's schema, whichever of the two consumer sets is registered first.
    private static void AddMessageEditedHandler(IServiceCollection services)
    {
        services.TryAddScoped<FeedWriter>();
        services.TryAddScoped<MessageEditedFeedHandler>();
        services.TryAddScoped<ForwardedCopyRefresher>();
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(MessageEditedHandler)))
        {
            services.AddIntegrationEventHandler<MessageEdited, MessageEditedHandler>(MessagingDbContext.Schema);
        }
    }

    /// <summary>
    /// Worker role, whatever the feature flags say (erasing is never behind a flag): <c>organization.member-removed</c> → the removed person's scheduled drafts are deleted.
    /// Needs <see cref="AddMessaging"/>.
    /// </summary>
    public static IServiceCollection AddMessagingErasure(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddIntegrationEventHandler<MemberRemoved, ScheduledMemberRemovedHandler>(MessagingDbContext.Schema);
    }

    /// <summary>Worker role: the maintenance job that deletes feed rows after 30 days (docs/adr/0010). Needs <c>AddMaintenanceJobRunner</c>.</summary>
    public static IServiceCollection AddMessagingJobs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddMaintenanceJob<ActivityRetentionJob>();
        // Reminders of saved messages (Phase 2 step 18); it claims nothing unless Features:SavedItems and Features:ActivityFeed are on.
        services.AddMaintenanceJob<ReminderDueJob>();
        // Erases the content of failed scheduled drafts after 7 days, whatever the flag says.
        services.AddMaintenanceJob<ScheduledRetentionJob>();
        // Closes the polls whose end has passed and erases the votes of anonymous ones (Phase 2 step 19), whatever the flag says.
        services.AddMaintenanceJob<PollCloseJob>();
        return services;
    }
}
