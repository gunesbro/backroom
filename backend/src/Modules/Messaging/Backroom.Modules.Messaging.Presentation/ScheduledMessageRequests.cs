using System.Text.Json;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A new scheduled message (docs/contracts/phase-2.md, "Server details (step 18)"): the body of a send (<c>Blocks</c> or plain <c>Text</c>), where it goes
/// (<c>ConversationId</c>; <c>ThreadRootMessageId</c> for a thread reply with <c>AlsoSendToChannel</c>; <c>ReplyToMessageId</c> for a quote) and <c>SendAt</c>,
/// an ISO 8601 time with a zone, from one minute to 120 days ahead.
/// </summary>
public sealed record CreateScheduledMessageRequest(
    Guid? ConversationId, Guid? ThreadRootMessageId, Guid? ReplyToMessageId, bool? AlsoSendToChannel, string? Text, JsonElement? Blocks, string? SendAt, IReadOnlyList<Guid>? Attachments = null);

/// <summary>A change to a scheduled message: a new body (<c>Blocks</c> or <c>Text</c>) and/or a new <c>SendAt</c>; a field that is absent stays.</summary>
public sealed record UpdateScheduledMessageRequest(string? Text, JsonElement? Blocks, string? SendAt, IReadOnlyList<Guid>? Attachments = null);
