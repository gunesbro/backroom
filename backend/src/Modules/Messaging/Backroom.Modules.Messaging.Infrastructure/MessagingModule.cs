using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Notifications.Contracts;
using Backroom.Modules.Organization.Contracts;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Channels;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Live;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

public static class MessagingModule
{
    /// <summary>The flag that turns the activity feed on (docs/contracts/phase-2.md, "Server details (step 13)"); the worker registers the feed writer only with it.</summary>
    public const string ActivityFeedFlag = ActivityFeed.Flag;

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
        services.TryAddSingleton(provider => new MessageSync(bool.TryParse(provider.GetRequiredService<IConfiguration>()[MessageSync.Flag], out var enabled) && enabled));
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
        services.TryAddScoped<IFeedStore, FeedStore>();
        services.TryAddScoped<ISyncStore, SyncStore>();
        services.TryAddScoped<FeedPending>();
        services.TryAddScoped<IChannelStore, ChannelStore>();
        services.TryAddScoped<IThreadStore, ThreadStore>();
        services.TryAddScoped<IConversationStore, ConversationStore>();
        services.TryAddScoped<IConversationReadAccess, ConversationReadAccess>();
        services.TryAddScoped<IMessageStore, MessageStore>();
        services.TryAddScoped<IReadStateStore, ReadStateStore>();
        services.TryAddScoped<IMessageFileAccess, MessageFileAccess>();
        services.TryAddScoped<IMessagePreviews, MessagePreviews>();
        services.TryAddScoped<AfterCommitLiveEvents>();
        services.TryAddScoped<MembershipService>();
        services.TryAddScoped<ChannelService>();
        services.TryAddScoped<ConversationService>();
        services.TryAddScoped<DirectMessageService>();
        services.TryAddScoped<ConversationManagementService>();
        services.TryAddScoped<ReadStateService>();
        services.TryAddScoped<MessageService>();
        services.TryAddScoped<ThreadService>();
        services.TryAddScoped<SyncService>();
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
        return services
            .AddIntegrationEventHandler<MessagePosted, MessagePostedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<MessageEdited, MessageEditedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<ConversationMemberAdded, MemberAddedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<ConversationMemberRemoved, MemberRemovedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<InvitationAcceptedEvent, InvitationAcceptedFeedHandler>(MessagingDbContext.Schema)
            .AddIntegrationEventHandler<SettingsChanged, MentionSettingsHandler>(MessagingDbContext.Schema);
    }

    /// <summary>Worker role: the maintenance job that deletes feed rows after 30 days (docs/adr/0010). Needs <c>AddMaintenanceJobRunner</c>.</summary>
    public static IServiceCollection AddMessagingJobs(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddMaintenanceJob<ActivityRetentionJob>();
        return services;
    }
}
