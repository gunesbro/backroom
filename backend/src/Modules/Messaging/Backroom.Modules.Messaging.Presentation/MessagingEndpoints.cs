using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Backroom.BuildingBlocks.Application.Accounts;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.BuildingBlocks.Presentation.Errors;
using Backroom.BuildingBlocks.Presentation.Organizations;
using Backroom.BuildingBlocks.Presentation.Persistence;
using Backroom.Modules.Messaging.Application.Channels;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Forwarding;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Modules.Messaging.Application.ReadStates;
using Backroom.Modules.Messaging.Application.Sidebar;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Application.Threads;
using Backroom.Modules.Permissions.Contracts;

namespace Backroom.Modules.Messaging.Presentation;

public static partial class MessagingEndpoints
{
    /// <summary>A channel name: 80 characters, a few bytes each, plus the JSON around it.</summary>
    // Room for the 50 initial members.
    private const long MaxCreateChannelRequestBytes = 8 * 1024;

    private const long MaxManagementRequestBytes = 8 * 1024;

    /// <summary>32 KB of blocks (MessageBlocks.MaxJsonBytes), or 4000 characters of text at up to four bytes each in UTF-8 (more when the JSON escapes them), plus the JSON around them.</summary>
    private const long MaxSendMessageRequestBytes = 64 * 1024;

    /// <summary>An epoch of 32 characters, two numbers and a mode, plus the JSON around them.</summary>
    private const long MaxReadStateRequestBytes = 1024;

    /// <summary>A prefs body (four small fields) or a section body (a name of 80 characters at up to four bytes each in UTF-8 or more escaped, and a few numbers), plus the JSON around them.</summary>
    private const long MaxSidebarRequestBytes = 4 * 1024;

    public static IEndpointRouteBuilder MapMessagingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/channels", ListChannelsAsync).InOrganization();
        // The permission depends on the kind (channels.create-public or channels.create-private): the service checks it.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/channels", CreateChannelAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxCreateChannelRequestBytes));
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations", ListConversationsAsync).InOrganization();
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/messages", ListMessagesAsync).InOrganization();
        // Sends and thread replies share one limit (20 per 10 seconds per account and organization), checked before the request is read.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/messages", SendMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SendRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSendMessageRequestBytes));
        // Threads (behind Features:Threads): a reply creates the thread on the first reply; followed threads and follow are personal.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/messages/{rootId:guid}/replies", ReplyAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SendRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSendMessageRequestBytes));
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/threads", ListThreadsAsync).InOrganization();
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/threads/{threadId:guid}/follow", FollowThreadAsync).InOrganization();
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/threads/{threadId:guid}/follow", UnfollowThreadAsync).InOrganization();
        // Edit and delete: a limit per account and organization (30 a minute each), checked before the request is read.
        endpoints.MapPatch("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}", EditMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(MessageEditRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSendMessageRequestBytes));
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}", DeleteMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(MessageDeleteRateLimitPolicy.Name);
        // Forwarding (behind Features:Forwarding): 10 calls a minute per account and organization, checked before the request is read.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}/forward", ForwardMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(ForwardRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSendMessageRequestBytes));
        // Reactions (behind Features:MessageReactions): one limit for adding and removing, 30 per 10 seconds per account and organization.
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}/reactions/{emoji}", AddReactionAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(ReactionRateLimitPolicy.Name);
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}/reactions/{emoji}", RemoveReactionAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(ReactionRateLimitPolicy.Name);
        // Pins (behind Features:MessagePins): one limit for pinning and unpinning, 30 a minute per account and organization.
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}/pin", PinMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(MessagePinRateLimitPolicy.Name);
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}/pin", UnpinMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(MessagePinRateLimitPolicy.Name);
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/pins", ListPinsAsync).InOrganization();
        // Read state and seen (behind Features:ReadState). "Mark all read" is limited to 6 a minute per account and organization.
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/read-state", SetReadStateAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxReadStateRequestBytes));
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/read-states/mark-all-read", MarkAllReadAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(MarkAllReadRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxReadStateRequestBytes));
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/messages/{messageId:guid}/seen", SeenAsync).InOrganization();
        // Sidebar prefs and sections (behind Features:SidebarPrefs): personal, 60 writes a minute per account and organization.
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/prefs", SetPrefsAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SidebarWriteRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSidebarRequestBytes));
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/sidebar/sections", ListSectionsAsync).InOrganization();
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/sidebar/sections", CreateSectionAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SidebarWriteRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSidebarRequestBytes));
        endpoints.MapPatch("/api/v1/orgs/{orgId:guid}/sidebar/sections/{sectionId}", UpdateSectionAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SidebarWriteRateLimitPolicy.Name)
            .WithMetadata(new RequestSizeLimitAttribute(MaxSidebarRequestBytes));
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/sidebar/sections/{sectionId}", DeleteSectionAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .RequireRateLimiting(SidebarWriteRateLimitPolicy.Name);
        MapSavedEndpoints(endpoints);
        MapPollEndpoints(endpoints);
        MapLinkEndpoints(endpoints);
        // Scheduled messages (behind Features:ScheduledMessages) and the off-hours check (behind Features:DirectMessages).
        endpoints.MapScheduledEndpoints();
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/sync", SyncDeltaAsync).InOrganization();
        // One REPEATABLE READ snapshot for the whole request (before InOrganization, which begins the unit of work).
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/sync/snapshot", SyncSnapshotAsync).WithRepeatableRead().InOrganization();
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/join", JoinAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization();
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/leave", LeaveAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization();


        // Admins see how many private channels exist and nothing else about them (owner decision 11).
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/private-channels/count", CountPrivateChannelsAsync)
            .InOrganization()
            .RequirePermission(SystemRoles.ChannelsManagePublic);
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}", GetConversationAsync).InOrganization();
        endpoints.MapPatch("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}", UpdateConversationAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxManagementRequestBytes));
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/archive", ArchiveAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization();
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/unarchive", UnarchiveAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization();
        endpoints.MapGet("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/members", ListMembersAsync).InOrganization();
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/members", AddMembersAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxManagementRequestBytes));
        endpoints.MapDelete("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/members/{accountId:guid}", RemoveMemberAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization();
        endpoints.MapPut("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/owner", TransferOwnershipAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxManagementRequestBytes));
        // DMs and group DMs (behind Features:DirectMessages): the 30 new ones an hour are counted from the stored rows; a group DM becomes a private channel in place.
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/dms", OpenDirectMessageAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxManagementRequestBytes));
        endpoints.MapPost("/api/v1/orgs/{orgId:guid}/conversations/{conversationId:guid}/convert-to-private-channel", ConvertToPrivateChannelAsync)
            .PublishLiveEventsAfterCommit()
            .InOrganization()
            .WithMetadata(new RequestSizeLimitAttribute(MaxManagementRequestBytes));

        return endpoints;
    }

    /// <summary>The rate limits of the messaging routes; the host also calls <c>UseRateLimiter</c>.</summary>
    public static IServiceCollection AddMessagingEndpoints(this IServiceCollection services)
    {
        services.AddOptions<SendRateLimitOptions>()
            .BindConfiguration(SendRateLimitOptions.SectionName)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<SendRateLimitOptions>, SendRateLimitOptionsValidator>();
        return services.AddRateLimiter(options =>
        {
            options.AddPolicy<string, SendRateLimitPolicy>(SendRateLimitPolicy.Name);
            options.AddPolicy<string, MessageEditRateLimitPolicy>(MessageEditRateLimitPolicy.Name);
            options.AddPolicy<string, MessageDeleteRateLimitPolicy>(MessageDeleteRateLimitPolicy.Name);
            options.AddPolicy<string, ForwardRateLimitPolicy>(ForwardRateLimitPolicy.Name);
            options.AddPolicy<string, ReactionRateLimitPolicy>(ReactionRateLimitPolicy.Name);
            options.AddPolicy<string, MessagePinRateLimitPolicy>(MessagePinRateLimitPolicy.Name);
            options.AddPolicy<string, PollVoteRateLimitPolicy>(PollVoteRateLimitPolicy.Name);
            options.AddPolicy<string, MarkAllReadRateLimitPolicy>(MarkAllReadRateLimitPolicy.Name);
            options.AddPolicy<string, SidebarWriteRateLimitPolicy>(SidebarWriteRateLimitPolicy.Name);
            options.AddPolicy<string, SavedWriteRateLimitPolicy>(SavedWriteRateLimitPolicy.Name);
            options.AddPolicy<string, ScheduledWriteRateLimitPolicy>(ScheduledWriteRateLimitPolicy.Name);
        });
    }

    private static async Task<IResult> EditMessageAsync(
        Guid messageId, EditMessageRequest request, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.EditAsync(account.AccountId, messageId, request.Blocks, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(edited => TypedResults.Ok(ToResponse(edited.Message, edited.Epoch)));
    }

    private static async Task<IResult> DeleteMessageAsync(
        Guid messageId, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.DeleteAsync(account.AccountId, messageId, cancellationToken);
        return result.Error == MessageService.EpochUnconfirmed ? EpochUnconfirmed(httpContext) : result.ToHttpResult();
    }

    private static async Task<IResult> ForwardMessageAsync(
        Guid messageId, ForwardMessageRequest request, ICurrentAccount account, ForwardService forwards, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var targets = request.Targets?.Select(target => target is null ? null : new ForwardTargetInput(target.ConversationId, target.AccountIds)).ToList();
        var result = await forwards.ForwardAsync(account.AccountId, messageId, targets, request.Note, request.ClientRequestId, cancellationToken);
        if (result.Refusal is { } refusal)
        {
            return refusal.Error == MessageService.EpochUnconfirmed ? EpochUnconfirmed(httpContext) : ForwardRefused(refusal);
        }

        var outcome = result.Outcome!;
        var response = new ForwardedCopiesResponse([.. outcome.Copies.Select(copy => new ForwardedCopyResponse(copy.ConversationId, copy.MessageId, copy.Seq, outcome.Epoch))]);
        return outcome.Created ? TypedResults.Created((string?)null, response) : TypedResults.Ok(response);
    }

    // The error as the other routes answer it; a refused target names its index in the request and a full original how many copies it still takes.
    private static IResult ForwardRefused(ForwardRefusal refusal)
    {
        if (refusal.Error.RetryAfter is null && refusal.TargetIndex is null && refusal.Remaining is null)
        {
            return refusal.Error.ToProblem();
        }

        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal) { [ErrorResults.CodeExtension] = refusal.Error.Code };
        if (refusal.Error.Reason is { } reason)
        {
            extensions[ErrorResults.ReasonExtension] = reason;
        }

        if (refusal.TargetIndex is { } index)
        {
            extensions["target"] = index;
        }

        if (refusal.Remaining is { } remaining)
        {
            extensions["remaining"] = remaining;
        }

        var problem = TypedResults.Problem(statusCode: refusal.Error.Kind.ToStatusCode(), detail: refusal.Error.Description, extensions: extensions);
        return refusal.Error.RetryAfter is { } retryAfter ? new RetryAfterProblem(problem, retryAfter) : problem;
    }

    // A problem with Retry-After (whole seconds, rounded up), for a refusal that also names its target (the DM brake).
    private sealed class RetryAfterProblem(Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult problem, TimeSpan retryAfter) : IResult, Microsoft.AspNetCore.Http.IStatusCodeHttpResult
    {
        public int? StatusCode => problem.StatusCode;

        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            httpContext.Response.Headers.RetryAfter = ((long)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return problem.ExecuteAsync(httpContext);
        }
    }

    private static async Task<IResult> AddReactionAsync(
        Guid messageId, string emoji, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await messages.AddReactionAsync(account.AccountId, messageId, emoji, cancellationToken), httpContext);

    private static async Task<IResult> RemoveReactionAsync(
        Guid messageId, string emoji, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await messages.RemoveReactionAsync(account.AccountId, messageId, emoji, cancellationToken), httpContext);

    private static async Task<IResult> PinMessageAsync(
        Guid messageId, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await messages.PinAsync(account.AccountId, messageId, cancellationToken), httpContext);

    private static async Task<IResult> UnpinMessageAsync(
        Guid messageId, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await messages.UnpinAsync(account.AccountId, messageId, cancellationToken), httpContext);

    private static async Task<IResult> ListPinsAsync(
        Guid conversationId, string? after, int? limit, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.ListPinsAsync(account.AccountId, conversationId, after, limit, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new PinsResponse([.. page.Messages.Select(ToResponse)], page.Next, page.Epoch, ToBoundary(page.Boundary))));
    }

    private static async Task<IResult> ListChannelsAsync(Guid? after, int? limit, ChannelService channels, CancellationToken cancellationToken)
    {
        var result = await channels.ListAsync(after, limit, cancellationToken);
        return result.ToHttpResult(page => TypedResults.Ok(new ChannelsResponse([.. page.Channels.Select(ToResponse)], page.Next)));
    }

    private static async Task<IResult> CreateChannelAsync(CreateChannelRequest request, ICurrentAccount account, ChannelService channels, CancellationToken cancellationToken)
    {
        var result = await channels.CreateAsync(
            account.AccountId, request.Name, request.Private ?? false, request.Description, request.MemberAccountIds, cancellationToken);
        return result.ToHttpResult(channel => TypedResults.Created((string?)null, ToResponse(channel)));
    }

    private static async Task<IResult> ListConversationsAsync(
        bool? archived, string? after, int? limit, string? filter, string? kind, string? q,
        ICurrentAccount account, ConversationService conversations, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await conversations.ListAsync(account.AccountId, archived ?? false, after, limit, filter, kind, q, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new ConversationsResponse(
                [.. page.Items.Select(item => new ConversationResponse(
                    item.Id, item.Kind, item.Name, item.CreatedAt,
                    item.ReadState is { } state ? new ConversationReadStateResponse(state.LastReadSeq, state.Version, state.UnreadCount) : null,
                    item.ParticipantAccountIds,
                    ToResponse(item.Prefs),
                    item.LastMessageAt,
                    item.Preview is { } preview ? new ConversationPreviewResponse(preview.MessageId, preview.AuthorAccountId, preview.Text) : null,
                    item.NoVisibleMessages ? true : null))],
                page.Next,
                page.Epoch)));
    }

    private static async Task<IResult> SetReadStateAsync(
        Guid conversationId, SetReadStateRequest request, ICurrentAccount account, ReadStateService readStates, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await readStates.SetAsync(account.AccountId, conversationId, request.Epoch, request.LastReadSeq, request.Version, request.Mode, cancellationToken);
        if (IsEpochUnconfirmed(result))
        {
            return EpochUnconfirmed(httpContext);
        }

        return result.ToHttpResult(state => state.Stale ? ReadStateStale(state) : TypedResults.Ok(new ReadStateResponse(state.LastReadSeq, state.Version, state.Epoch)));
    }

    private static async Task<IResult> MarkAllReadAsync(ICurrentAccount account, ReadStateService readStates, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await readStates.MarkAllReadAsync(account.AccountId, cancellationToken), httpContext);

    private static async Task<IResult> SyncDeltaAsync(
        string? since, int? limit, ICurrentAccount account, SyncService sync, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await sync.DeltaAsync(account.AccountId, since, limit, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new SyncDeltaResponse(
                page.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                [.. page.Activity.Select(row => new SyncActivityResponse(row.FeedSeq, row.Kind, row.ConversationId, row.MessageId, row.ActorAccountId, row.CreatedAt))],
                [.. page.Conversations.Select(item => new SyncConversationResponse(item.Id, item.Kind, item.ChangeSeq, item.LastMessageSeq, item.Archived, ToResponse(item.ReadState), ToResponse(item.Prefs), ToBoundary(item.Boundary)))],
                page.Next,
                page.Cursor,
                page.Flags.Pending,
                page.Flags.Degraded,
                SectionsOnSync.Of(page.Sections))));
    }

    private static async Task<IResult> SyncSnapshotAsync(
        string? after, int? limit, ICurrentAccount account, SyncService sync, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await sync.SnapshotAsync(account.AccountId, after, limit, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new SyncSnapshotResponse(
                page.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                page.Cursor,
                [.. page.Conversations.Select(item => new SnapshotConversationResponse(
                    item.Id, item.Kind, item.Name, item.CreatedAt, item.ChangeSeq, item.LastMessageSeq, item.Archived, ToResponse(item.ReadState), item.ParticipantAccountIds,
                    ToResponse(item.Prefs), ToBoundary(item.Boundary)))],
                page.Next,
                page.FollowedThreads is null
                    ? null
                    : [.. page.FollowedThreads.Select(item => new FollowedThreadResponse(
                        item.ThreadId, item.ConversationId, item.RootMessageId, item.ReplyCount, item.LastReplyAt,
                        new ConversationReadStateResponse(item.ReadState.LastReadSeq, item.ReadState.Version, item.ReadState.UnreadCount), item.RootHidden ? true : null))],
                page.OpenMentions is null ? null : [.. page.OpenMentions.Select(mention => new OpenMentionResponse(mention.ConversationId, mention.MessageId, mention.Seq))],
                SectionsOnSync.Of(page.Sections))));
    }

    private static async Task<IResult> SetPrefsAsync(
        Guid conversationId, JsonElement body, ICurrentAccount account, SidebarService sidebar, CancellationToken cancellationToken) =>
        (await sidebar.SetPrefsAsync(account.AccountId, conversationId, body, cancellationToken)).ToHttpResult(prefs => TypedResults.Ok(ToResponse(prefs)));

    private static async Task<IResult> ListSectionsAsync(ICurrentAccount account, SidebarService sidebar, CancellationToken cancellationToken) =>
        (await sidebar.ListSectionsAsync(account.AccountId, cancellationToken))
            .ToHttpResult(sections => TypedResults.Ok(new SectionsResponse([.. sections.Select(ToResponse)])));

    private static async Task<IResult> CreateSectionAsync(JsonElement body, ICurrentAccount account, SidebarService sidebar, CancellationToken cancellationToken) =>
        (await sidebar.CreateSectionAsync(account.AccountId, body, cancellationToken)).ToHttpResult(section => TypedResults.Created((string?)null, ToResponse(section)));

    private static async Task<IResult> UpdateSectionAsync(
        string sectionId, JsonElement body, ICurrentAccount account, SidebarService sidebar, CancellationToken cancellationToken) =>
        (await sidebar.UpdateSectionAsync(account.AccountId, sectionId, body, cancellationToken)).ToHttpResult(section => TypedResults.Ok(ToResponse(section)));

    private static async Task<IResult> DeleteSectionAsync(string sectionId, ICurrentAccount account, SidebarService sidebar, CancellationToken cancellationToken) =>
        (await sidebar.DeleteSectionAsync(account.AccountId, sectionId, cancellationToken)).ToHttpResult();

    internal static PrefsResponse? ToResponse(ConversationPrefs? prefs) =>
        prefs is null ? null : new PrefsResponse(prefs.Starred, prefs.Muted, SidebarService.MutedUntilText(prefs), prefs.Hidden, prefs.SectionId);

    internal static SectionResponse ToResponse(SidebarSection section) =>
        new(section.Id, section.Kind, section.Name, section.Position, section.Collapsed, section.Show, section.Sort, section.MaxItems);

    private static SyncReadStateResponse? ToResponse(SyncReadState? state) =>
        state is null ? null : new SyncReadStateResponse(state.LastReadSeq, state.Version, state.SeenSeq, state.UnreadCount);

    private static async Task<IResult> SeenAsync(Guid messageId, ICurrentAccount account, ReadStateService readStates, CancellationToken cancellationToken) =>
        (await readStates.SeenAsync(account.AccountId, messageId, cancellationToken)).ToHttpResult(seen => TypedResults.Ok(new SeenResponse(seen.Count, seen.Accounts)));

    /// <summary>
    /// An automatic read with an older version (docs/contracts/phase-2.md, flow 3): <c>409 messaging.read_state_stale</c> with the current
    /// state, which the client adopts. The request is committed (a seen move it made stays, see <see cref="StaleReadStateResult"/>).
    /// </summary>
    private static StaleReadStateResult ReadStateStale(ReadStateAnswer current) => new(
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            detail: ReadStateService.ReadStateStale.Description,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [ErrorResults.CodeExtension] = ReadStateService.ReadStateStale.Code,
                ["lastReadSeq"] = current.LastReadSeq,
                ["version"] = current.Version,
                ["epoch"] = current.Epoch,
            }));

    private static async Task<IResult> ListMessagesAsync(
        Guid conversationId,
        string? epoch,
        long? before,
        long? after,
        [FromQuery(Name = "changed_after")] long? changedAfter,
        Guid? around,
        int? limit,
        ICurrentAccount account,
        MessageService messages,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        if (around is { } anchorId)
        {
            var aroundResult = await messages.ListAroundAsync(account.AccountId, conversationId, anchorId, epoch, before, after, changedAfter, limit, cancellationToken);
            return IsEpochUnconfirmed(aroundResult)
                ? EpochUnconfirmed(httpContext)
                : aroundResult.ToHttpResult(page => TypedResults.Ok(new MessagesAroundResponse(
                    [.. page.Messages.Select(ToResponse)], page.Before, page.After, new MessageAnchorResponse(page.Anchor.Id, page.Anchor.Seq), page.Epoch, ToBoundary(page.Boundary))));
        }

        var result = await messages.ListAsync(account.AccountId, conversationId, epoch, before, after, changedAfter, limit, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new MessagesResponse(
                [.. page.Messages.Select(ToResponse)], page.Next, page.Epoch, ToBoundary(page.Boundary), page.BoundaryReached ? true : null)));
    }

    private static HistoryBoundaryResponse? ToBoundary(Backroom.Modules.Messaging.Application.History.HistoryBoundary? boundary) =>
        boundary is null ? null : new HistoryBoundaryResponse(boundary.VisibleFrom, boundary.VisibleFromSeq, Backroom.Modules.Messaging.Application.History.HistoryBoundary.PlanReason);

    private static async Task<IResult> SendMessageAsync(
        Guid conversationId, SendMessageRequest request, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.SendAsync(account.AccountId, conversationId, request.ClientMessageId, request.Text, request.Blocks, request.ReplyToMessageId, request.Attachments, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(sent => sent.Created
                ? TypedResults.Created((string?)null, ToResponse(sent.Message, sent.Epoch))
                : TypedResults.Ok(ToResponse(sent.Message, sent.Epoch)));
    }

    private static async Task<IResult> ReplyAsync(
        Guid conversationId, Guid rootId, ReplyRequest request, ICurrentAccount account, MessageService messages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await messages.ReplyAsync(
            account.AccountId, conversationId, rootId, request.ClientMessageId, request.Text, request.Blocks, request.AlsoSendToChannel ?? false, request.Attachments, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(reply =>
            {
                var response = new SentReplyResponse(ToResponse(reply.Sent.Message, reply.Sent.Epoch), reply.ThreadId);
                return reply.Sent.Created ? TypedResults.Created((string?)null, response) : (IResult)TypedResults.Ok(response);
            });
    }

    private static async Task<IResult> ListThreadsAsync(
        string? after, int? limit, bool? unread, ICurrentAccount account, ThreadService threads, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await threads.ListAsync(account.AccountId, after, limit, unread ?? false, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(page => TypedResults.Ok(new FollowedThreadsResponse(
                [.. page.Items.Select(item => new FollowedThreadResponse(
                    item.ThreadId, item.ConversationId, item.RootMessageId, item.ReplyCount, item.LastReplyAt,
                    new ConversationReadStateResponse(item.ReadState.LastReadSeq, item.ReadState.Version, item.ReadState.UnreadCount), item.RootHidden ? true : null))],
                page.Next,
                page.Epoch)));
    }

    private static async Task<IResult> FollowThreadAsync(Guid threadId, ICurrentAccount account, ThreadService threads, CancellationToken cancellationToken) =>
        (await threads.SetFollowingAsync(account.AccountId, threadId, following: true, cancellationToken)).ToHttpResult();

    private static async Task<IResult> UnfollowThreadAsync(Guid threadId, ICurrentAccount account, ThreadService threads, CancellationToken cancellationToken) =>
        (await threads.SetFollowingAsync(account.AccountId, threadId, following: false, cancellationToken)).ToHttpResult();

    private static bool IsEpochUnconfirmed<T>(Result<T> result) => !result.IsSuccess && result.Error == MessageService.EpochUnconfirmed;

    /// <summary>
    /// No number can be handed out while the cell has no confirmed epoch (docs/adr/0011, "Cell epoch"): the same answer
    /// as a fenced write (<c>Retry-After</c>, never cached), so clients retry after the worker has reconnected.
    /// </summary>
    private static ProblemHttpResult EpochUnconfirmed(HttpContext httpContext)
    {
        httpContext.Response.Headers.RetryAfter = "5";
        httpContext.Response.Headers.CacheControl = "no-store";
        return TypedResults.Problem(
            statusCode: StatusCodes.Status503ServiceUnavailable,
            detail: MessageService.EpochUnconfirmed.Description,
            extensions: new Dictionary<string, object?>(StringComparer.Ordinal) { [ErrorResults.CodeExtension] = MessageService.EpochUnconfirmed.Code });
    }

    private static async Task<IResult> JoinAsync(
        Guid conversationId, ICurrentAccount account, MembershipService memberships, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await memberships.JoinAsync(account.AccountId, conversationId, cancellationToken), httpContext);

    private static async Task<IResult> LeaveAsync(
        Guid conversationId, ICurrentAccount account, MembershipService memberships, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await memberships.LeaveAsync(account.AccountId, conversationId, cancellationToken), httpContext);

    // Changes that take a change number answer 503 while the cell has no confirmed epoch.
    private static IResult ToHttpResult(Result result, HttpContext httpContext) =>
        result.Error == MessageService.EpochUnconfirmed ? EpochUnconfirmed(httpContext) : result.ToHttpResult();

    private static ChannelResponse ToResponse(ChannelEntry channel) => new(channel.Id, channel.Kind, channel.Name, channel.Description, channel.CreatedAt);

    private static async Task<IResult> CountPrivateChannelsAsync(ConversationManagementService conversations, CancellationToken cancellationToken) =>
        TypedResults.Ok(new PrivateChannelCountResponse(await conversations.CountPrivateChannelsAsync(cancellationToken)));

    private static async Task<IResult> GetConversationAsync(
        Guid conversationId, ICurrentAccount account, ConversationManagementService conversations, CancellationToken cancellationToken) =>
        (await conversations.GetAsync(account.AccountId, conversationId, cancellationToken)).ToHttpResult(conversation => TypedResults.Ok(ToResponse(conversation)));

    private static async Task<IResult> OpenDirectMessageAsync(
        CreateDirectMessageRequest request, ICurrentAccount account, DirectMessageService directMessages, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await directMessages.OpenAsync(account.AccountId, request.AccountIds, cancellationToken);
        if (IsEpochUnconfirmed(result))
        {
            return EpochUnconfirmed(httpContext);
        }

        return result.ToHttpResult(opened =>
        {
            var entry = opened.Entry;
            var response = new DirectMessageResponse(
                entry.Id, entry.Kind, entry.Name, entry.CreatedAt, entry.ParticipantAccountIds ?? [],
                entry.ReadState is { } state ? new ConversationReadStateResponse(state.LastReadSeq, state.Version, state.UnreadCount) : null,
                opened.Epoch);
            return opened.Created ? TypedResults.Created((string?)null, response) : (IResult)TypedResults.Ok(response);
        });
    }

    private static async Task<IResult> ConvertToPrivateChannelAsync(
        Guid conversationId, ConvertToPrivateChannelRequest request, ICurrentAccount account, ConversationManagementService conversations, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await conversations.ConvertToPrivateChannelAsync(account.AccountId, conversationId, request.Name, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(conversation => TypedResults.Ok(ToResponse(conversation)));
    }

    private static async Task<IResult> UpdateConversationAsync(
        Guid conversationId, UpdateConversationRequest request, ICurrentAccount account, ConversationManagementService conversations, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await conversations.UpdateAsync(account.AccountId, conversationId, request.Name, request.Description, cancellationToken);
        return IsEpochUnconfirmed(result)
            ? EpochUnconfirmed(httpContext)
            : result.ToHttpResult(conversation => TypedResults.Ok(ToResponse(conversation)));
    }

    private static async Task<IResult> ArchiveAsync(
        Guid conversationId, ICurrentAccount account, ConversationManagementService conversations, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await conversations.ArchiveAsync(account.AccountId, conversationId, cancellationToken);
        return ToHttpResult(result, httpContext);
    }

    private static async Task<IResult> UnarchiveAsync(
        Guid conversationId, ICurrentAccount account, ConversationManagementService conversations, HttpContext httpContext, CancellationToken cancellationToken)
    {
        var result = await conversations.UnarchiveAsync(account.AccountId, conversationId, cancellationToken);
        return ToHttpResult(result, httpContext);
    }

    private static async Task<IResult> ListMembersAsync(
        Guid conversationId, Guid? after, int? limit, ICurrentAccount account, MembershipService memberships, CancellationToken cancellationToken)
    {
        var result = await memberships.ListAsync(account.AccountId, conversationId, after, limit, cancellationToken);
        return result.ToHttpResult(page => TypedResults.Ok(new ConversationMembersResponse(
            [.. page.Items.Select(member => new ConversationMemberResponse(member.AccountId, member.Role, member.JoinedAt))], page.Next?.ToString("D"))));
    }

    private static async Task<IResult> AddMembersAsync(
        Guid conversationId, AddMembersRequest request, ICurrentAccount account, MembershipService memberships, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await memberships.AddAsync(account.AccountId, conversationId, request.AccountIds, cancellationToken), httpContext);

    private static async Task<IResult> RemoveMemberAsync(
        Guid conversationId, Guid accountId, ICurrentAccount account, MembershipService memberships, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await memberships.RemoveAsync(account.AccountId, conversationId, accountId, cancellationToken), httpContext);

    private static async Task<IResult> TransferOwnershipAsync(
        Guid conversationId, TransferOwnershipRequest request, ICurrentAccount account, MembershipService memberships, HttpContext httpContext, CancellationToken cancellationToken) =>
        ToHttpResult(await memberships.TransferOwnershipAsync(account.AccountId, conversationId, request.AccountId, cancellationToken), httpContext);

    private static ConversationDetailResponse ToResponse(ConversationDetails conversation) => new(
        conversation.Id, conversation.Kind, conversation.Name, conversation.Description, conversation.CreatedAt, conversation.ArchivedAt,
        conversation.MemberCount, conversation.OwnerAccountId, conversation.Role, conversation.ParticipantAccountIds);

    private static MessageQuoteResponse? ToQuote(MessageQuote? quote) =>
        quote is null ? null : new(quote.MessageId, quote.AuthorAccountId, quote.Text, quote.Deleted);

    private static ReactionResponse[]? ToReactions(IReadOnlyList<ReactionSummary>? reactions) =>
        reactions is null ? null : [.. reactions.Select(reaction => new ReactionResponse(reaction.Emoji, reaction.Count, reaction.ReactedByMe, reaction.Sample))];

    // Absent while the pins flag is off, null for an unpinned message and a tombstone, otherwise who pinned it and when.
    private static PinResponse? ToPin(PinState? state) =>
        state is null ? null : state.Pin is { } pin ? new PinResponse(pin.By, pin.At) : PinResponse.NotPinned;

    private static ThreadSummaryResponse? ToThread(ThreadSummary? thread) =>
        thread is null ? null : new(thread.ThreadId, thread.ReplyCount, thread.LastReplyAt, thread.Following);

    private static ForwardResponse? ToForward(ForwardView? view) => view is null
        ? null
        : new(new ForwardSourceResponse(view.SourceKind, view.SourceName), view.Deleted, view.OriginalMessageId, view.OriginalConversationId, view.ThreadId, view.RootMessageId, view.AuthorAccountId, view.Blocks, view.Text, view.CreatedAt, view.Hidden ? true : null);

    // Absent while the attachments flag is off, empty for a message without files and for a tombstone's absence.
    private static AttachmentResponse[]? ToAttachments(IReadOnlyList<Backroom.Modules.Files.Contracts.FileAttachment>? files) =>
        files is null ? null : [.. files.Select(file => new AttachmentResponse(file.FileId, file.Name, file.Size, Application.Attachments.MessageAttachments.KindName(file.Kind), file.HasThumbnail))];

    private static BroadcastOfResponse? ToBroadcast(BroadcastReference? reference) =>
        reference is null ? null : new(reference.MessageId, reference.ThreadId, reference.RootMessageId);

    // A tombstone answers with its numbers and times only (docs/adr/0011): no author, no client id, no content; a deleted root keeps its
    // thread summary, so its thread stays reachable (docs/contracts/phase-2.md, flow 2: deleting a root keeps its thread under a tombstone).
    private static MessageResponse ToResponse(MessageEntry message) => message.DeletedAt is null
        ? new(message.Id, message.Seq, message.VersionSeq, message.ClientMessageId, message.AuthorAccountId, message.Text, message.Blocks, message.CreatedAt, null, message.EditedAt, ToQuote(message.ReplyTo), ToReactions(message.Reactions), ToPin(message.Pinned), message.Kind, ToThread(message.Thread), ToBroadcast(message.BroadcastOf), ToForward(message.Forward), message.NoteBlocks, ToSaved(message.Saved), ToAttachments(message.Attachments))
        : new(message.Id, message.Seq, message.VersionSeq, null, null, null, null, message.CreatedAt, message.DeletedAt, null, Pinned: ToPin(message.Pinned), Thread: ToThread(message.Thread));

    private static SentMessageResponse ToResponse(MessageEntry message, string epoch) => message.DeletedAt is null
        ? new(message.Id, message.Seq, message.VersionSeq, message.ClientMessageId, message.AuthorAccountId, message.Text, message.Blocks, message.CreatedAt, null, message.EditedAt, epoch, ToQuote(message.ReplyTo), ToReactions(message.Reactions), ToPin(message.Pinned), message.Kind, ToThread(message.Thread), ToBroadcast(message.BroadcastOf), ToForward(message.Forward), message.NoteBlocks, ToSaved(message.Saved), ToAttachments(message.Attachments))
        : new(message.Id, message.Seq, message.VersionSeq, null, null, null, null, message.CreatedAt, message.DeletedAt, null, epoch, Pinned: ToPin(message.Pinned), Thread: ToThread(message.Thread));
}
