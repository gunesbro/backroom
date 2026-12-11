using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Application.Threads;

/// <summary>
/// Followed threads (docs/contracts/phase-2.md, flow 3 "Thread followers and the activity feed"; HTTP <c>GET /threads</c>, <c>PUT</c> and
/// <c>DELETE /threads/{threadId}/follow</c>). Following is personal: every statement names the caller's account. A thread the caller cannot
/// read (read access is the parent's) is <c>404 messaging.conversation_not_found</c> for follow and unfollow, Owner and Admin included, and
/// never appears in the list, which filters by the current read access in its one statement (a person who left a private channel keeps their
/// follower rows, which simply stop showing). Nobody learns who else follows a thread: no route answers followers.
/// </summary>
internal sealed partial class ThreadService(
    IThreadStore threads,
    IConversationStore conversations,
    IOrganizationContext context,
    ICellEpoch cellEpoch,
    ThreadsFeature feature,
    History.HistoryBoundaries boundaries,
    TimeProvider timeProvider,
    ILogger<ThreadService> logger)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    public static readonly Error ThreadsUnavailable =
        Error.NotFound("messaging.threads_unavailable", "Threads are not available yet.");

    /// <summary><c>GET .../threads?after=&amp;limit=&amp;unread=</c>: the caller's followed threads, newest reply first.</summary>
    public async Task<Result<FollowedThreadPage>> ListAsync(Guid accountId, string? after, int? limit, bool unreadOnly, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return ThreadsUnavailable;
        }

        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return ConversationService.PageInvalid;
        }

        var cursorAt = DateTimeOffset.MaxValue;
        var cursorId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        if (after is not null && !ConversationCursor.TryDecode(after, out cursorAt, out cursorId))
        {
            return ConversationService.CursorInvalid;
        }

        if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is not { } confirmed)
        {
            return MessageService.EpochUnconfirmed;
        }

        // One more than asked for tells whether another page follows.
        var found = await threads.ListFollowedAsync(OrganizationId, accountId, cursorAt, cursorId, pageSize + 1, unreadOnly, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
        var epoch = confirmed.ToString(CultureInfo.InvariantCulture);
        return found.Count > pageSize
            ? new FollowedThreadPage([.. found.Take(pageSize)], ConversationCursor.Encode(found[pageSize - 1].LastReplyAt, found[pageSize - 1].ThreadId), epoch)
            : new FollowedThreadPage(found, null, epoch);
    }

    /// <summary><c>PUT</c> (<paramref name="following"/>) or <c>DELETE .../threads/{threadId}/follow</c>; idempotent.</summary>
    public async Task<Result> SetFollowingAsync(Guid accountId, Guid threadId, bool following, CancellationToken cancellationToken)
    {
        if (!feature.Enabled)
        {
            return ThreadsUnavailable;
        }

        var organizationId = OrganizationId;
        if (await conversations.FindAsync(organizationId, threadId, accountId, cancellationToken) is not { IsThread: true, CanRead: true })
        {
            return MessageService.ConversationNotFound;
        }

        await threads.SetFollowingAsync(organizationId, accountId, threadId, following, StoredTime.Now(timeProvider), cancellationToken);
        LogFollowChanged(logger, threadId, organizationId, accountId, following);
        return Result.Success;
    }

    private Guid OrganizationId =>
        context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization.");

    // Ids only.
    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Thread {ThreadId} in organization {OrganizationId}: account {AccountId} following {Following}.")]
    private static partial void LogFollowChanged(ILogger logger, Guid threadId, Guid organizationId, Guid accountId, bool following);
}
