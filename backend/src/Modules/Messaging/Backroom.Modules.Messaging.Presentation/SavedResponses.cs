using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The reader's own saved state of a message (<c>saved</c> on a message read). <c>RemindAt</c> is the pending reminder; it is left out when there is
/// none, so <c>saved: {}</c> is a saved message without a reminder.
/// </summary>
public sealed record SavedResponse(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RemindAt = null);

/// <summary>The answer to a save: the message and its pending reminder (left out when there is none).</summary>
public sealed record SavedStateResponse(
    Guid MessageId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RemindAt = null);

/// <summary>
/// One entry of the saved list: <c>ConversationId</c> is the conversation the reader reads the message in (a thread reply's parent, with
/// <c>ThreadId</c> the thread), <c>SavedAt</c> when it was saved, <c>RemindAt</c> the pending reminder, <c>Message</c> the message as every read shows it.
/// </summary>
public sealed record SavedItemResponse(
    Guid ConversationId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ThreadId,
    DateTimeOffset SavedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RemindAt,
    MessageResponse Message);

/// <summary>A page of the saved list, <c>Next</c> the opaque <c>after</c> of the following page (<c>null</c> at the end) and <c>Epoch</c> the cell epoch the numbers in the messages belong to.</summary>
public sealed record SavedItemsResponse(IReadOnlyList<SavedItemResponse> Items, string? Next, string Epoch);
