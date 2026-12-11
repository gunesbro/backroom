using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Application.Polls;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;

namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// Polls (docs/contracts/phase-2.md, flow 4 and "Server details (step 19, polls)"; HTTP <c>POST .../conversations/{id}/polls</c>, <c>GET /polls/{messageId}</c>,
/// <c>PUT</c> and <c>DELETE /polls/{messageId}/vote</c>, <c>POST /polls/{messageId}/close</c> and <c>GET /polls/{messageId}/options/{optionId}/voters</c>). A poll is a
/// message of kind <c>poll</c>: creating one follows the rules of a send. Every route needs read access to the poll's conversation; an unknown message, one that
/// is not a poll, a deleted one and one the caller cannot read are the same <c>404 messaging.poll_not_found</c>, Owner and Admin included. Behind <c>Features:Polls</c>.
/// <para>
/// Writes (a vote, a withdrawal, a close) take the poll row first and then the conversation's row, the one order every change to a poll keeps (so a delete of the
/// poll message and the closing job cannot deadlock with a vote), then the conversation's next change number becomes the message's <c>version_seq</c> and
/// <c>PollChanged</c> goes out after the commit. Anonymous polls: the vote rows exist only to keep one vote per person; no read, event, log or audit entry
/// holds them against a person, and closing deletes them in the closing transaction.
/// </para>
/// </summary>
internal sealed partial class MessageService
{
    public const int MinPollOptions = 2;

    public const int MaxPollOptions = 10;

    public static readonly TimeSpan MinPollDuration = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan MaxPollDuration = TimeSpan.FromDays(90);

    /// <summary>A poll without an end time closes this long after its creation (the closing job applies it; reads already show it as the end).</summary>
    public static readonly TimeSpan DefaultPollDuration = TimeSpan.FromDays(30);

    public static readonly Error PollsUnavailable =
        Error.NotFound("messaging.polls_unavailable", "Polls are not available yet.");

    public static readonly Error PollInvalid =
        Error.Validation("messaging.poll_invalid", "A poll needs a client message id, a question of 1 to 300 characters, 2 to 10 different options of 1 to 100 characters and a valid end time; the reason names what was refused.");

    public static readonly Error PollNotFound =
        Error.NotFound("messaging.poll_not_found", "There is no such poll.");

    public static readonly Error PollClosed =
        Error.Conflict("messaging.poll_closed", "The poll is closed.");

    public static readonly Error PollVoteInvalid =
        Error.Validation("messaging.poll_vote_invalid", "A vote names 1 to 10 different options of the poll, and one only unless the poll allows several; the reason names what was refused.");

    public static readonly Error PollNotCreator =
        Error.Forbidden("messaging.poll_not_creator", "Only the creator can close a poll.");

    public static readonly Error PollResultsHidden =
        Error.Forbidden("messaging.poll_results_hidden", "The results of this poll are not shown to you yet.");

    public static readonly Error PollVotersNotFound =
        Error.NotFound("messaging.poll_voters_not_found", "There is no such list of voters.");

    /// <summary>Creates a poll as a message of kind <c>poll</c> (the rules of a send: read access, an open membership, not archived, the epoch, the idempotent client id, the conversation's row lock and numbers).</summary>
    public async Task<Result<SentPoll>> CreatePollAsync(Guid authorAccountId, Guid conversationId, PollInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!pollsFeature.Enabled)
        {
            return PollsUnavailable;
        }

        // Everything that needs no data first.
        if (input.ClientMessageId is not { } clientId || clientId == Guid.Empty)
        {
            return PollInvalid.WithReason("client_message_id");
        }

        if (!PollText.TryPrepareQuestion(input.Question, out var question))
        {
            return PollInvalid.WithReason("question");
        }

        if (input.Options is not { Count: >= MinPollOptions and <= MaxPollOptions } rawOptions)
        {
            return PollInvalid.WithReason("options");
        }

        var options = new List<string>(rawOptions.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawOptions)
        {
            if (!PollText.TryPrepareOption(raw, out var option))
            {
                return PollInvalid.WithReason("options.text");
            }

            if (!seen.Add(PollText.WithoutFormatCharacters(option)))
            {
                return PollInvalid.WithReason("options.duplicate");
            }

            options.Add(option);
        }

        var visibility = input.ResultsVisibility ?? PollResultsVisibility.AfterVoting;
        if (!PollResultsVisibility.IsValid(visibility))
        {
            return PollInvalid.WithReason("results_visibility");
        }

        DateTimeOffset? closesAt = null;
        if (input.ClosesAt is not null)
        {
            if (!Sidebar.SidebarParsing.TryTime(input.ClosesAt, out var parsedEnd))
            {
                return PollInvalid.WithReason("closes_at");
            }

            closesAt = parsedEnd;
        }

        var organizationId = OrganizationId;
        var access = await conversations.FindAsync(organizationId, conversationId, authorAccountId, cancellationToken);
        if (access is not { CanRead: true })
        {
            return ConversationNotFound;
        }

        // A poll is a message of a conversation; a thread holds replies only.
        if (access.IsThread)
        {
            return PollInvalid.WithReason("conversation.thread");
        }

        if (access.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!access.IsMember)
        {
            return NotMember;
        }

        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // A repeat is answered before any lock, as for a send.
        if (await messages.FindAsync(conversationId, authorAccountId, clientId, cancellationToken) is { } stored)
        {
            return await RepeatPollAsync(authorAccountId, stored, epoch, cancellationToken);
        }

        var now = StoredTime.Now(timeProvider);
        if (closesAt is { } end && (end < now + MinPollDuration || end > now + MaxPollDuration))
        {
            return PollInvalid.WithReason("closes_at");
        }

        var parsed = MessageBlocks.FromPlainText(question);
        if (await channels.NextSequenceAsync(organizationId, conversationId, now, cancellationToken) is not { } seq)
        {
            return ConversationNotFound;
        }

        var message = new NewMessage(
            ids.NewId(), organizationId, conversationId, seq, authorAccountId, clientId, question, MessageBlocks.ToJson(parsed.Blocks), now, Kind: MessageKinds.Poll);
        if (await messages.AddAsync(message, cancellationToken) is not { } storedBlocks)
        {
            // Another create with the same client id committed in between: the first stays, and the number taken here is put back, as for a send.
            await channels.RestoreLastMessageAsync(organizationId, conversationId, cancellationToken);
            var existing = await messages.FindAsync(conversationId, authorAccountId, clientId, cancellationToken)
                ?? throw new InvalidOperationException("The message exists by its unique index but could not be read.");
            return await RepeatPollAsync(authorAccountId, existing, epoch, cancellationToken);
        }

        await pollStore.AddAsync(new NewPoll(organizationId, message.Id, question, input.Multiple ?? false, input.Anonymous ?? false, visibility, now, closesAt, options), cancellationToken);
        await readStateService.AdvanceOnSendAsync(organizationId, authorAccountId, conversationId, seq, cancellationToken);

        // As a send: a message in a DM or group DM produces a feed row, which needs the mark.
        var postedEventId = ids.NewId();
        if (feedPending.Enabled && access.Kind is ConversationKinds.Dm or ConversationKinds.GroupDm)
        {
            await feedPending.RecordAsync(organizationId, postedEventId, now, cancellationToken);
        }

        await outbox.AddAsync(
            new MessagePosted(postedEventId, organizationId, now, conversationId, message.Id, authorAccountId, now, access.Kind, seq),
            cancellationToken);
        liveEvents.Add(new MessagePostedV2Payload(
            organizationId,
            conversationId,
            new LiveMessageV2(message.Id, seq, seq, MessageKinds.Poll, clientId, authorAccountId, MessageBlocks.ToLive(parsed.Blocks), question, now),
            seq,
            epoch));

        var entry = new MessageEntry(
            message.Id, seq, seq, clientId, authorAccountId, question, storedBlocks, now, DeletedAt: null,
            Reactions: messageReactions.Enabled ? [] : null, Pinned: messagePins.Enabled ? PinState.NotPinned : null, Kind: MessageKinds.Poll);
        var record = await pollStore.FindAsync(message.Id, authorAccountId, forUpdate: false, cancellationToken)
            ?? throw new InvalidOperationException("The poll was stored but could not be read.");
        LogPollCreated(logger, message.Id, conversationId, organizationId, authorAccountId);
        return new SentPoll(new SentMessage(await WithReactionsAsync(authorAccountId, entry, cancellationToken), Created: true, epoch), ToPollView(record, epoch, now));
    }

    private async Task<Result<SentPoll>> RepeatPollAsync(Guid accountId, MessageEntry stored, string epoch, CancellationToken cancellationToken)
    {
        // The client id of a message that is not a poll cannot be used again for one.
        if (!string.Equals(stored.Kind, MessageKinds.Poll, StringComparison.Ordinal))
        {
            return PollInvalid.WithReason("client_message_id");
        }

        var record = stored.DeletedAt is null ? await pollStore.FindAsync(stored.Id, accountId, forUpdate: false, cancellationToken) : null;
        return new SentPoll(
            new SentMessage(await WithReactionsAsync(accountId, stored, cancellationToken), Created: false, epoch),
            record is null ? null : ToPollView(record, epoch, StoredTime.Now(timeProvider)));
    }

    /// <summary>The poll as the caller sees it: the counts only when the results are visible to them, their own choice only to them.</summary>
    public async Task<Result<PollView>> GetPollAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        if (!pollsFeature.Enabled)
        {
            return PollsUnavailable;
        }

        if (await ResolvePollAsync(accountId, messageId, cancellationToken) is null)
        {
            return PollNotFound;
        }

        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        return await pollStore.FindAsync(messageId, accountId, forUpdate: false, cancellationToken) is { } record
            ? ToPollView(record, epoch, StoredTime.Now(timeProvider))
            : PollNotFound;
    }

    /// <summary>
    /// Casts the caller's vote, or changes it while the poll is open: <paramref name="optionIds"/> are the options chosen (exactly one unless the poll allows several),
    /// replacing any earlier choice. The same choice again changes nothing and announces nothing.
    /// </summary>
    public async Task<Result<PollView>> VoteAsync(Guid accountId, Guid messageId, IReadOnlyList<int>? optionIds, CancellationToken cancellationToken)
    {
        if (!pollsFeature.Enabled)
        {
            return PollsUnavailable;
        }

        if (optionIds is not { Count: >= 1 and <= MaxPollOptions } || optionIds.Any(id => id is < 1 or > MaxPollOptions) || optionIds.Distinct().Count() != optionIds.Count)
        {
            return PollVoteInvalid.WithReason("option_ids");
        }

        return await ChangePollAsync(
            accountId,
            messageId,
            checkPoll: poll => poll.Multiple || optionIds.Count == 1
                ? optionIds.All(id => poll.Options.Any(option => option.OptionId == id)) ? null : PollVoteInvalid.WithReason("option_ids")
                : PollVoteInvalid.WithReason("multiple"),
            apply: (organizationId, now, token) => pollStore.ReplaceVotesAsync(organizationId, messageId, accountId, optionIds, now, token),
            requireCreator: false,
            cancellationToken);
    }

    /// <summary>Withdraws the caller's vote while the poll is open; without a vote nothing changes.</summary>
    public async Task<Result<PollView>> RemoveVoteAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        if (!pollsFeature.Enabled)
        {
            return PollsUnavailable;
        }

        return await ChangePollAsync(
            accountId, messageId, checkPoll: null, apply: (_, _, token) => pollStore.RemoveVotesAsync(messageId, accountId, token), requireCreator: false, cancellationToken);
    }

    /// <summary>Closes the poll now (its creator only). An anonymous poll's vote rows are deleted in the same transaction; the counts stay.</summary>
    public async Task<Result<PollView>> ClosePollAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        if (!pollsFeature.Enabled)
        {
            return PollsUnavailable;
        }

        return await ChangePollAsync(
            accountId, messageId, checkPoll: null, apply: (_, now, token) => pollStore.CloseAsync(messageId, now, token), requireCreator: true, cancellationToken);
    }

    // The common path of a vote, a withdrawal and a close: read access, then the open membership (writes need the right to post), the epoch, the poll row lock
    // and the conversation's, the poll's checks, the change itself and, if it changed something, the number and the live event (no outbox row, as for a pin).
    private async Task<Result<PollView>> ChangePollAsync(
        Guid accountId, Guid messageId, Func<PollRecord, Error?>? checkPoll, Func<Guid, DateTimeOffset, CancellationToken, Task<bool>> apply, bool requireCreator, CancellationToken cancellationToken)
    {
        var organizationId = OrganizationId;
        if (await ResolvePollAsync(accountId, messageId, cancellationToken) is not { } resolved)
        {
            return PollNotFound;
        }

        var (head, access) = resolved;
        if (requireCreator && head.AuthorAccountId != accountId)
        {
            return PollNotCreator;
        }

        if (access.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!access.IsMember)
        {
            return NotMember;
        }

        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        // The poll row first (it also waits for a delete or a close that is running), then the conversation's row: what was checked above is checked again,
        // because a delete, an archive or a removal that committed meanwhile is visible now.
        var now = StoredTime.Now(timeProvider);
        if (await pollStore.FindAsync(messageId, accountId, forUpdate: true, cancellationToken) is not { } record)
        {
            return PollNotFound;
        }

        if (await LockTargetAsync(organizationId, head, accountId, cancellationToken) is not { CanRead: true } locked)
        {
            return PollNotFound;
        }

        if (locked.Archived)
        {
            return MembershipService.ConversationArchived;
        }

        if (!locked.IsMember)
        {
            return NotMember;
        }

        if (IsPollClosed(record, now))
        {
            return PollClosed;
        }

        if (checkPoll?.Invoke(record) is { } refusal)
        {
            return refusal;
        }

        if (await apply(organizationId, now, cancellationToken))
        {
            var change = await conversations.TouchAsync(organizationId, head.ConversationId, cancellationToken);
            await messages.SetVersionAsync(messageId, change.ChangeSeq, cancellationToken);
            liveEvents.Add(new PollChangedPayload(organizationId, head.ConversationId, messageId, change.ChangeSeq, change.ChangeSeq, epoch));
            LogPollChanged(logger, messageId, head.ConversationId, organizationId);
        }

        return await pollStore.FindAsync(messageId, accountId, forUpdate: false, cancellationToken) is { } changed
            ? ToPollView(changed, epoch, now)
            : PollNotFound;
    }

    /// <summary>
    /// The voters of an option, newest vote first, for a non-anonymous poll whose results the caller may see. An anonymous poll, an unknown option and an
    /// unknown or unreadable poll are the same <c>404 messaging.poll_voters_not_found</c>; results not shown yet are <c>403 messaging.poll_results_hidden</c>.
    /// </summary>
    public async Task<Result<PollVoterPage>> ListPollVotersAsync(
        Guid accountId, Guid messageId, int optionId, string? after, int? limit, CancellationToken cancellationToken)
    {
        if (!pollsFeature.Enabled)
        {
            return PollsUnavailable;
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

        if (await ResolvePollAsync(accountId, messageId, cancellationToken) is null)
        {
            return PollVotersNotFound;
        }

        if (await EpochAsync(cancellationToken) is not { } epoch)
        {
            return EpochUnconfirmed;
        }

        if (await pollStore.FindAsync(messageId, accountId, forUpdate: false, cancellationToken) is not { Anonymous: false } record
            || !record.Options.Any(option => option.OptionId == optionId))
        {
            return PollVotersNotFound;
        }

        if (!ToPollView(record, epoch, StoredTime.Now(timeProvider)).ResultsVisible)
        {
            return PollResultsHidden;
        }

        // One more than asked for tells whether another page follows.
        var found = await pollStore.ListVotersAsync(messageId, optionId, cursorAt, cursorId, pageSize + 1, cancellationToken);
        var page = found.Count > pageSize ? found.Take(pageSize).ToArray() : found;
        var next = found.Count > pageSize ? ConversationCursor.Encode(page[^1].VotedAt, page[^1].AccountId) : null;
        return new PollVoterPage(page, next, epoch);
    }

    // The message must be a live poll in a conversation the account can read; anything else is not told apart.
    private async Task<(MessageHead Head, ConversationAccess Access)?> ResolvePollAsync(Guid accountId, Guid messageId, CancellationToken cancellationToken)
    {
        if (await messages.FindHeadAsync(messageId, cancellationToken) is not { Deleted: false } head
            || !string.Equals(head.Kind, MessageKinds.Poll, StringComparison.Ordinal)
            || await conversations.FindAsync(OrganizationId, head.ConversationId, accountId, cancellationToken) is not { CanRead: true } access
            || await IsHiddenAsync(head, cancellationToken))
        {
            return null;
        }

        return (head, access);
    }

    private static bool IsPollClosed(PollRecord poll, DateTimeOffset now) =>
        poll.ClosedAt is not null || (poll.ClosesAt ?? poll.CreatedAt + DefaultPollDuration) <= now;

    /// <summary>The poll for one reader: the end shown is the stored one or the default; the counts are left out unless the results are visible to the reader.</summary>
    private static PollView ToPollView(PollRecord poll, string epoch, DateTimeOffset now)
    {
        var endsAt = poll.ClosesAt ?? poll.CreatedAt + DefaultPollDuration;
        var closed = IsPollClosed(poll, now);
        // An anonymous poll past its end shows no own choice, even before the closing job deleted the vote rows.
        var mine = poll.Anonymous && closed ? [] : poll.Options.Where(option => option.Mine).Select(option => option.OptionId).ToArray();
        var visible = poll.ResultsVisibility switch
        {
            PollResultsVisibility.Always => true,
            PollResultsVisibility.AfterVoting => closed || mine.Length > 0,
            _ => closed,
        };

        return new PollView(
            poll.MessageId,
            poll.ConversationId,
            poll.VersionSeq,
            poll.Question,
            poll.Multiple,
            poll.Anonymous,
            poll.ResultsVisibility,
            poll.CreatedAt,
            endsAt,
            poll.ClosedAt ?? (closed ? endsAt : null),
            closed,
            visible,
            visible ? poll.VoterCount : null,
            [.. poll.Options.Select(option => new PollOptionView(option.OptionId, option.Text, visible ? option.VoteCount : null))],
            mine,
            epoch);
    }

    // Ids only: never the question, an option or a voter.
    [LoggerMessage(EventId = 41, Level = LogLevel.Debug, Message = "Poll {MessageId} created in conversation {ConversationId} of organization {OrganizationId} by account {AccountId}.")]
    private static partial void LogPollCreated(ILogger logger, Guid messageId, Guid conversationId, Guid organizationId, Guid accountId);

    [LoggerMessage(EventId = 42, Level = LogLevel.Debug, Message = "Poll {MessageId} in conversation {ConversationId} of organization {OrganizationId} changed.")]
    private static partial void LogPollChanged(ILogger logger, Guid messageId, Guid conversationId, Guid organizationId);
}
