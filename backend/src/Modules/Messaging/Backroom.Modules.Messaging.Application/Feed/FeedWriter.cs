using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Cells;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Feed;

/// <summary>
/// Writes the feed rows of one integration event and announces them (docs/adr/0011, "Thread followers and a personal activity feed";
/// docs/contracts/phase-2.md, "Server details (step 13)"). Runs in the consumer's unit of work, which has entered the event's
/// organization: the rows, the removal of the event's <c>feed_pending</c> row and the <c>messaging.activity-added.v1</c> outbox rows
/// commit together, so a failure leaves all of it undone and the event is retried. The live <c>ActivityAdded</c> goes out after the
/// commit, best effort: clients that miss it find the row through sync.
/// </summary>
internal sealed partial class FeedWriter(
    IFeedStore store,
    IOutbox outbox,
    IIdGenerator ids,
    ICellEpoch cellEpoch,
    ILiveEventPublisher live,
    AfterCommitActions afterCommit,
    TimeProvider timeProvider,
    ILogger<FeedWriter> logger)
{
    /// <summary>
    /// The most rows one event writes (bounded fan-out): a thread with more followers than this tells the first ones by account id and the
    /// rest only through the thread's unread state, which does not depend on the feed.
    /// </summary>
    public const int MaxRecipients = 5_000;

    /// <summary>The most accounts one statement writes; the cursor rows it locks are released together at the commit.</summary>
    public const int WriteBatchSize = 500;

    /// <summary>
    /// Writes one row per entry and removes the event's pending row. Entries need no particular order or uniqueness: an account is
    /// written once (its first entry), and the rows are written in account order. Past <see cref="MaxRecipients"/> the entries of the higher
    /// precedence stay (mention, quoted reply, thread reply, direct message), then the lower account ids.
    /// With <paramref name="requiresPending"/> (every event that the sending transaction records) the rows are written only if that
    /// transaction recorded the event as pending: the app and the worker read the flag separately, and an event the app did not mark
    /// (flag off there, or an old event replayed) must not produce rows the app's own direct writes already cover.
    /// </summary>
    public async Task WriteAsync(
        Guid organizationId, Guid sourceEventId, IEnumerable<FeedEntry> entries, Guid? conversationId, Guid? messageId, Guid actorAccountId,
        CancellationToken cancellationToken, bool requiresPending = true)
    {
        ArgumentNullException.ThrowIfNull(entries);

        // The writer's own marker leaves with the rows (or finds there are none): the sync flag clears as soon as the writer has caught up.
        if (await store.CompletePendingAsync(organizationId, sourceEventId, cancellationToken) == 0 && requiresPending)
        {
            return;
        }

        var distinct = entries
            .DistinctBy(entry => entry.AccountId)
            .ToList();
        if (distinct.Count > MaxRecipients)
        {
            LogCapped(logger, sourceEventId, organizationId, distinct.Count);
            distinct = distinct.OrderBy(entry => Rank(entry.Kind)).ThenBy(entry => entry.AccountId).Take(MaxRecipients).ToList();
        }

        distinct.Sort((left, right) => left.AccountId.CompareTo(right.AccountId));

        var now = StoredTime.Now(timeProvider);
        var written = new List<WrittenFeedRow>(distinct.Count);
        for (var offset = 0; offset < distinct.Count; offset += WriteBatchSize)
        {
            var batch = distinct.GetRange(offset, Math.Min(WriteBatchSize, distinct.Count - offset));
            written.AddRange(await store.WriteAsync(organizationId, batch, conversationId, messageId, actorAccountId, now, cancellationToken));
        }

        if (written.Count == 0)
        {
            return;
        }

        // Notifications decides what each person gets. Removal rows are only for clients' caches and notify nobody.
        foreach (var group in written.Where(row => row.Kind != ActivityKinds.Removed).GroupBy(row => row.Kind, StringComparer.Ordinal))
        {
            var accounts = group.Select(row => row.AccountId).Order().ToList();
            for (var offset = 0; offset < accounts.Count; offset += ActivityAdded.MaxAccounts)
            {
                var chunk = accounts.GetRange(offset, Math.Min(ActivityAdded.MaxAccounts, accounts.Count - offset));
                await outbox.AddAsync(
                    new ActivityAdded(ids.NewId(), organizationId, now, group.Key, conversationId, messageId, actorAccountId, chunk), cancellationToken);
            }
        }

        if (await cellEpoch.ConfirmedEpochAsync(cancellationToken) is { } epoch)
        {
            var epochText = epoch.ToString(CultureInfo.InvariantCulture);
            var payloads = written
                .Select(row => new ActivityAddedPayload(organizationId, row.AccountId, row.Seq, row.Kind, conversationId, messageId, epochText))
                .ToList();
            afterCommit.Add(token => PublishAsync(payloads, token));
        }

        LogWritten(logger, sourceEventId, organizationId, written.Count);
    }

    private static int Rank(string kind) => kind switch
    {
        ActivityKinds.Mention => 0,
        ActivityKinds.QuotedReply => 1,
        ActivityKinds.ThreadReply => 2,
        ActivityKinds.DirectMessage => 3,
        _ => 4,
    };

    private async Task PublishAsync(List<ActivityAddedPayload> payloads, CancellationToken cancellationToken)
    {
        foreach (var payload in payloads)
        {
            try
            {
                await live.PublishAsync(payload, cancellationToken);
            }
#pragma warning disable CA1031 // Best effort: the row is committed, a client that misses the live event finds it through sync.
            catch (Exception exception) when (exception is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogAnnounceFailed(logger, exception.GetType().Name, payload.OrgId, payload.FeedSeq);
            }
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Event {EventId} of organization {OrganizationId} wrote {Rows} feed rows.")]
    private static partial void LogWritten(ILogger logger, Guid eventId, Guid organizationId, int rows);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "Event {EventId} of organization {OrganizationId} concerns {Recipients} people; only the first part got feed rows.")]
    private static partial void LogCapped(ILogger logger, Guid eventId, Guid organizationId, int recipients);

    // The exception type only: its message could carry the payload.
    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "Announcing feed row {FeedSeq} of organization {OrganizationId} failed ({ExceptionType}).")]
    private static partial void LogAnnounceFailed(ILogger logger, string exceptionType, Guid organizationId, long feedSeq);
}
