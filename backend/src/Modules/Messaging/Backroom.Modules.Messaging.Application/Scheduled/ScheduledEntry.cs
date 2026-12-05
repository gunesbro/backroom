namespace Backroom.Modules.Messaging.Application.Scheduled;

/// <summary>
/// A stored scheduled message with its content, as only its author reads it. Exactly one of <paramref name="Text"/> (a plain send) and
/// <paramref name="BlocksJson"/> (the canonical block array of a rich text send) is set.
/// </summary>
internal sealed record ScheduledEntry(
    Guid Id,
    Guid AccountId,
    Guid ConversationId,
    Guid? ThreadRootMessageId,
    Guid? ReplyToMessageId,
    bool AlsoSendToChannel,
    string? Text,
    string? BlocksJson,
    DateTimeOffset SendAt,
    string Status,
    string? FailureCode,
    DateTimeOffset? FailedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClaimedUntil = null);

/// <summary>A scheduled message to insert (always <c>pending</c>).</summary>
internal sealed record NewScheduledMessage(
    Guid Id,
    Guid OrgId,
    Guid AccountId,
    Guid ConversationId,
    Guid? ThreadRootMessageId,
    Guid? ReplyToMessageId,
    bool AlsoSendToChannel,
    string? Text,
    string? BlocksJson,
    DateTimeOffset SendAt,
    DateTimeOffset CreatedAt);

/// <summary>One page of the author's list: <paramref name="Next"/> is the cursor of the next page, <see langword="null"/> on the last.</summary>
internal sealed record ScheduledPage(IReadOnlyList<ScheduledEntry> Items, string? Next);

/// <summary>What a successful send of a scheduled message made: the message, and its thread for a thread reply.</summary>
internal sealed record ScheduledSent(Guid ConversationId, Guid MessageId, Guid? ThreadId);

/// <summary>A change to a stored scheduled message; <see cref="Text"/> and <see cref="BlocksJson"/> replace the content together (both set to null: unchanged).</summary>
internal sealed record ScheduledPatch(bool SetContent, string? Text, string? BlocksJson, bool SetSendAt, DateTimeOffset SendAt);
