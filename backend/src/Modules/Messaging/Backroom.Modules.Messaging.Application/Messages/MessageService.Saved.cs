using System.Text.Json;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Sidebar;
using Backroom.Modules.Realtime.Contracts;
using Backroom.Modules.Messaging.Application.Saved;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Saved messages and reminders (docs/contracts/phase-2.md, flow 2 "Pins and saved messages", flow 5 "Reminders" and "Server details (step 18, saved
/// and reminders)"; HTTP <c>PUT</c> and <c>DELETE /saved/{messageId}</c> and <c>GET /saved</c>). Saving is personal: every statement names the caller's
/// account, nothing lists another person's rows, and Owner and Admin roles give nothing more. Saving needs read access to the message (an unknown, an
/// unreadable and a deleted message are the same <c>404 messaging.message_not_found</c>). Behind <c>Features:SavedItems</c>.
/// </summary>
internal sealed partial class MessageService
{
    /// <summary>At most this many saved messages per person (the contract's limit).</summary>
    public const int MaxSavedItems = 5_000;

    /// <summary>A reminder is at least this far ahead.</summary>
    public static readonly TimeSpan MinReminderLead = TimeSpan.FromMinutes(1);

    /// <summary>A reminder is at most this far ahead (366 days, so a leap year is covered, like a mute).</summary>
    public static readonly TimeSpan MaxReminderAhead = TimeSpan.FromDays(366);

    public static readonly Error SavedUnavailable =
        Error.NotFound("messaging.saved_items_unavailable", "Saved messages are not available yet.");

    public static readonly Error SavedLimit =
        Error.Conflict("messaging.saved_limit", "A person can save at most 5,000 messages; remove one first.");

    public static readonly Error SavedInvalid =
        Error.Validation("messaging.saved_invalid", "The request is not valid; the reason names the field.");

    /// <summary>
    /// <c>PUT /saved/{messageId} { remindAt? }</c>: saves the message (a repeat changes nothing). A <c>remindAt</c> (ISO 8601 with a zone, 1 minute to
    /// 366 days ahead) sets the reminder (saving the message first if needed), <c>null</c> clears it, and an absent field keeps what there is.
    /// </summary>
    public async Task<Result<SavedState>> SaveAsync(Guid accountId, Guid messageId, JsonElement? body, CancellationToken cancellationToken)
    {
        if (!savedFeature.Enabled)
        {
            return SavedUnavailable;
        }

        var parsed = ParseSavedBody(body);
        if (!parsed.IsSuccess)
        {
            return parsed.Error;
        }

        var (setReminder, remindAt) = parsed.GetValueOrThrow();

        // Read access first: nothing, not even a bad time, is answered for a message the caller cannot read.
        var organizationId = OrganizationId;
        if (await FindTargetAsync(messageId, cancellationToken) is not { Deleted: false } head
            || await conversations.FindAsync(organizationId, head.ConversationId, accountId, cancellationToken) is not { CanRead: true })
        {
            return MessageNotFound;
        }

        var now = StoredTime.Now(timeProvider);
        if (remindAt is { } at && (at < now + MinReminderLead || at > now + MaxReminderAhead))
        {
            return SavedInvalid.WithReason("remind_at");
        }

        // The person's lock first, as a statement of its own: the limit and the insert are then one step for concurrent saves.
        await savedItems.LockAsync(organizationId, accountId, cancellationToken);
        var write = await savedItems.SaveAsync(organizationId, accountId, head.Id, now, setReminder, remindAt, MaxSavedItems, cancellationToken);
        switch (write.Outcome)
        {
            case SavedWrite.MessageGone:
                return MessageNotFound;
            case SavedWrite.LimitReached:
                return SavedLimit;
        }

        if (write.Changed)
        {
            liveEvents.Add(new SavedChangedPayload(organizationId, accountId, head.Id));
            LogSavedChanged(logger, head.Id, organizationId, accountId);
        }

        return new SavedState(write.RemindAt);
    }

    /// <summary>
    /// <c>DELETE /saved/{messageId}</c>: removes the caller's own saved entry and reminder. Idempotent, and it needs no read access: it only ever
    /// touches the caller's own row, so the person can clean up after losing access.
    /// </summary>
    public async Task<Result> UnsaveAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        if (!savedFeature.Enabled)
        {
            return SavedUnavailable;
        }

        // A reference row ("also send to channel") stands for its reply, which is what a save keeps.
        var organizationId = OrganizationId;
        var head = await messages.FindHeadAsync(messageId, cancellationToken);
        IReadOnlyCollection<Guid> ids = head?.BroadcastOf is { } reply ? [messageId, reply] : [messageId];
        if (await savedItems.RemoveAsync(organizationId, accountId, ids, cancellationToken))
        {
            liveEvents.Add(new SavedChangedPayload(organizationId, accountId, head?.BroadcastOf ?? messageId));
            LogSavedChanged(logger, messageId, organizationId, accountId);
        }

        return Result.Success;
    }

    /// <summary>
    /// <c>GET /saved?tab=saved|reminders&amp;after=&amp;limit=</c>: the caller's saved messages, newest saved first, or with <c>tab=reminders</c> only those
    /// with a pending reminder, soonest first. Filtered by the caller's access now, in the page statement: a message they can no longer read and a
    /// deleted one are left out (the rows stay, so a rejoin brings them back).
    /// </summary>
    public async Task<Result<SavedPage>> ListSavedAsync(Guid accountId, string? tab, string? after, int? limit, CancellationToken cancellationToken)
    {
        if (!savedFeature.Enabled)
        {
            return SavedUnavailable;
        }

        if (tab is not (null or SavedTabs.Saved or SavedTabs.Reminders))
        {
            return SavedInvalid.WithReason("tab");
        }

        var reminders = tab == SavedTabs.Reminders;
        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return PageInvalid;
        }

        var cursorAt = reminders ? DateTimeOffset.MinValue : DateTimeOffset.MaxValue;
        var cursorId = reminders ? Guid.Empty : Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        if (after is not null && !ConversationCursor.TryDecode(after, out cursorAt, out cursorId))
        {
            return ConversationService.CursorInvalid;
        }

        // The numbers in the items belong to this epoch, like in every read of messages.
        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // One more than asked for tells whether another page follows.
        var found = await savedItems.ListAsync(OrganizationId, accountId, reminders, cursorAt, cursorId, pageSize + 1, await boundaries.VisibleFromAsync(cancellationToken), cancellationToken);
        var page = found.Count > pageSize ? found.Take(pageSize).ToArray() : found;
        string? next = null;
        if (found.Count > pageSize)
        {
            var last = page[^1];
            next = ConversationCursor.Encode(reminders ? last.RemindAt!.Value : last.SavedAt, last.Message.Id);
        }

        // A quote of a message the plan hides shows as deleted (the boundary of each item's own conversation, from the node's cache).
        var shown = new List<MessageEntry>(page.Count);
        foreach (var item in page)
        {
            shown.Add(await HideQuoteAsync(item.ThreadId ?? item.ConversationId, item.Message, cancellationToken));
        }

        var entries = await WithReactionsAsync(accountId, shown, cancellationToken);
        return new SavedPage([.. page.Select((item, index) => item with { Message = entries[index] })], next, epoch);
    }

    /// <summary>
    /// The pages' messages with the reader's own <c>saved</c>: with the flag off none, otherwise one statement for the whole page (none when it has
    /// no live message). A page that already carries it (the saved list) is left alone. Tombstones carry none.
    /// </summary>
    private async Task<IReadOnlyList<MessageEntry>> WithSavedAsync(Guid accountId, IReadOnlyList<MessageEntry> entries, CancellationToken cancellationToken)
    {
        if (!savedFeature.Enabled)
        {
            return entries;
        }

        var wanted = entries.Where(entry => entry.DeletedAt is null && entry.Saved is null).Select(entry => entry.ContentId).Distinct().ToArray();
        if (wanted.Length == 0)
        {
            return entries;
        }

        var mine = await savedItems.GetAsync(OrganizationId, accountId, wanted, cancellationToken);
        if (mine.Count == 0)
        {
            return entries;
        }

        return
        [
            .. entries.Select(entry => entry.DeletedAt is null && entry.Saved is null && mine.TryGetValue(entry.ContentId, out var remindAt)
                ? entry with { Saved = new SavedState(remindAt) }
                : entry),
        ];
    }

    private static Result<(bool SetReminder, DateTimeOffset? RemindAt)> ParseSavedBody(JsonElement? body)
    {
        if (body is not { } element)
        {
            return (false, null);
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            return SavedInvalid.WithReason("body");
        }

        var setReminder = false;
        DateTimeOffset? remindAt = null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name != "remindAt")
            {
                continue;
            }

            switch (property.Value.ValueKind)
            {
                case JsonValueKind.Null:
                    setReminder = true;
                    break;
                case JsonValueKind.String when SidebarParsing.TryTime(property.Value.GetString(), out var at):
                    setReminder = true;
                    remindAt = at;
                    break;
                default:
                    return SavedInvalid.WithReason("remind_at");
            }
        }

        return (setReminder, remindAt);
    }

    // Ids only.
    [LoggerMessage(EventId = 40, Level = LogLevel.Debug, Message = "Saved entry of message {MessageId} in organization {OrganizationId} changed by account {AccountId}.")]
    private static partial void LogSavedChanged(ILogger logger, Guid messageId, Guid organizationId, Guid accountId);
}
