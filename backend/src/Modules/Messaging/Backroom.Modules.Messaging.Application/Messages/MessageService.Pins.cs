using System.Globalization;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Channels;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Pins (docs/contracts/phase-2.md, flow 2 "Pins and saved messages"; HTTP <c>PUT</c> and <c>DELETE .../messages/{id}/pin</c> and
/// <c>GET .../conversations/{id}/pins</c>). Pinning and unpinning need the permission <c>messages.pin</c> and the right to post (read
/// access, then an open membership in a conversation that is not archived), like an edit; whoever holds them may unpin any pin. An unknown
/// message, one the caller cannot read and a deleted one are the same <c>404 messaging.message_not_found</c>, checked first. Both are
/// idempotent: pinning a pinned message and unpinning one that is not pinned change nothing, take no change number and announce nothing. A
/// real change takes the conversation's next change number as the message's <c>version_seq</c> (so sync sees it) and announces
/// <c>PinChanged</c> to the conversation's group after the commit. No integration event: the contract lists none for pins. The pins of a
/// message are erased by its delete.
/// <para>
/// The limit of 100 pins per conversation is checked under the conversation row lock, which every change to the conversation's messages takes.
/// </para>
/// </summary>
internal sealed partial class MessageService
{
    public const int MaxPinsPerConversation = 100;

    public static readonly Error PinLimit =
        Error.Conflict("messaging.pin_limit", "A conversation takes at most 100 pinned messages; unpin one first.");

    public static readonly Error PinsUnavailable =
        Error.NotFound("messaging.pins_unavailable", "Pins are not available yet.");

    /// <summary>Pins the message.</summary>
    public Task<Result> PinAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken) =>
        ChangePinAsync(accountId, messageId, pin: true, cancellationToken);

    /// <summary>Unpins the message.</summary>
    public Task<Result> UnpinAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken) =>
        ChangePinAsync(accountId, messageId, pin: false, cancellationToken);

    private async Task<Result> ChangePinAsync(Guid accountId, Guid messageId, bool pin, CancellationToken cancellationToken)
    {
        if (!messagePins.Enabled)
        {
            return PinsUnavailable;
        }

        // A reference row ("also send to channel") stands for its reply: the pin is the reply's, in the reply's thread (Phase 2 step 12).
        var organizationId = OrganizationId;
        if (await FindTargetAsync(messageId, cancellationToken) is not { Deleted: false } head
            || await conversations.FindAsync(organizationId, head.ConversationId, accountId, cancellationToken) is not { CanRead: true } access)
        {
            return MessageNotFound;
        }

        messageId = head.Id;

        if (access.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!access.IsMember)
        {
            return NotMember;
        }

        if (!await permissions.HasPermissionAsync(accountId, SystemRoles.MessagesPin, cancellationToken))
        {
            return ChannelService.Forbidden;
        }

        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // The row lock first: the limit and the change number then follow commit order. What was checked above is checked again, because
        // a delete, an archive or a removal that committed in between is visible now.
        if (await LockTargetAsync(organizationId, head, accountId, cancellationToken) is not { CanRead: true } locked)
        {
            return MessageNotFound;
        }

        if (await messages.FindHeadAsync(messageId, cancellationToken) is not { Deleted: false })
        {
            return MessageNotFound;
        }

        if (locked.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!locked.IsMember)
        {
            return NotMember;
        }

        var now = StoredTime.Now(timeProvider);
        if (pin)
        {
            switch (await messages.AddPinAsync(organizationId, head.ConversationId, messageId, accountId, now, cancellationToken))
            {
                case PinAdd.Exists:
                    return Result.Success;
                case PinAdd.LimitReached:
                    return PinLimit;
            }
        }
        else if (!await messages.RemovePinAsync(messageId, cancellationToken))
        {
            return Result.Success;
        }

        // A real change: the next change number becomes the message's version.
        var change = await conversations.TouchAsync(organizationId, head.ConversationId, cancellationToken);
        await messages.SetVersionAsync(messageId, change.ChangeSeq, cancellationToken);
        var pinned = pin ? new LivePin(accountId, now.ToString("O", CultureInfo.InvariantCulture)) : null;
        var (liveConversation, liveThread) = LiveTarget(head);
        liveEvents.Add(new PinChangedPayload(organizationId, liveConversation, messageId, change.ChangeSeq, change.ChangeSeq, pinned, epoch, liveThread));
        if (await TouchBroadcastAsync(organizationId, head, cancellationToken) is { } row)
        {
            liveEvents.Add(new PinChangedPayload(organizationId, row.ConversationId, row.RowId, row.ChangeSeq, row.ChangeSeq, pinned, epoch));
        }

        LogPinChanged(logger, messageId, head.ConversationId, organizationId, accountId);
        return Result.Success;
    }

    /// <summary>
    /// The conversation's pinned messages, newest pin first, for anyone who can read it. <paramref name="after"/> is the opaque cursor of
    /// an earlier answer (<c>400 messaging.cursor_invalid</c> if it is not one); <paramref name="limit"/> is 1 to 100, default 50.
    /// </summary>
    public async Task<Result<PinPage>> ListPinsAsync(Guid accountId, Guid conversationId, string? after, int? limit, CancellationToken cancellationToken)
    {
        if (!messagePins.Enabled)
        {
            return PinsUnavailable;
        }

        var pageSize = limit ?? DefaultPageSize;
        if (pageSize is < 1 or > MaxPageSize)
        {
            return PageInvalid;
        }

        var cursorAt = DateTimeOffset.MaxValue;
        var cursorId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        if (after is not null && !ConversationCursor.TryDecode(after, out cursorAt, out cursorId))
        {
            return ConversationService.CursorInvalid;
        }

        var access = await conversations.FindAsync(OrganizationId, conversationId, accountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return ConversationNotFound;
        }

        // The numbers in the items belong to this epoch, like in every read of messages.
        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // One more than asked for tells whether another page follows. Pins of messages the plan hides are left out in the statement (step 20).
        var boundary = await boundaries.GetAsync(conversationId, cancellationToken);
        var found = await messages.ListPinsAsync(conversationId, cursorAt, cursorId, pageSize + 1, accountId, boundary?.VisibleFromSeq ?? 0, cancellationToken);
        var page = found.Count > pageSize ? found.Take(pageSize).ToArray() : found;
        var last = page.Count > 0 ? page[^1] : null;
        var next = found.Count > pageSize ? ConversationCursor.Encode(last!.Pinned!.Pin!.At, last.Id) : null;
        return new PinPage(await WithReactionsAsync(accountId, HideQuotes(page, boundary), cancellationToken), next, epoch, boundary);
    }

    // Ids only.
    [LoggerMessage(EventId = 5, Level = LogLevel.Debug, Message = "Pin of message {MessageId} in conversation {ConversationId} of organization {OrganizationId} changed by account {AccountId}.")]
    private static partial void LogPinChanged(ILogger logger, Guid messageId, Guid conversationId, Guid organizationId, Guid accountId);
}
