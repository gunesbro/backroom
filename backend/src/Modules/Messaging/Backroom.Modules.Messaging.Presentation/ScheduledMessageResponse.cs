using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A scheduled message as only its author reads it. <c>Text</c> (a plain send) or <c>Blocks</c> (a rich text send, the canonical block array) holds the body, the
/// other is <c>null</c>. <c>Status</c> is <c>pending</c> or <c>failed</c>; a failed one carries <c>FailureCode</c> and <c>FailedAt</c> (for example <c>conversation_archived</c> or
/// <c>not_a_member</c>) and is deleted 7 days after it failed.
/// </summary>
public sealed record ScheduledMessageResponse(
    Guid Id,
    Guid ConversationId,
    Guid? ThreadRootMessageId,
    Guid? ReplyToMessageId,
    bool AlsoSendToChannel,
    string? Text,
    [property: JsonConverter(typeof(RawJsonConverter))] string? Blocks,
    DateTimeOffset SendAt,
    string Status,
    string? FailureCode,
    DateTimeOffset? FailedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A page of the author's scheduled messages by send time; <c>Next</c> is the opaque <c>after</c> of the next page (<c>null</c> at the end).</summary>
public sealed record ScheduledMessagesResponse(IReadOnlyList<ScheduledMessageResponse> Items, string? Next);

/// <summary>What "send now" made: the message, and its thread for a thread reply.</summary>
public sealed record ScheduledSentResponse(Guid ConversationId, Guid MessageId, Guid? ThreadId);

/// <summary>
/// One other person of a DM or group DM: whether it is outside working hours where they are (22:00 to 07:00 their time), their local time (<c>HH:mm</c>) and the
/// instant working hours next start (UTC), the latter two only when known; never their time zone. A person with no known zone is never outside hours.
/// </summary>
public sealed record RecipientHoursResponse(Guid AccountId, bool OutsideHours, string? LocalTime, DateTimeOffset? NextStart);

/// <summary>The other open members of a DM or group DM, at most 8, by account id.</summary>
public sealed record RecipientHoursListResponse(IReadOnlyList<RecipientHoursResponse> Items);
