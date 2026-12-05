using Backroom.Modules.Messaging.Application.Messages;

namespace Backroom.Modules.Messaging.Application.Saved;

/// <summary>
/// One entry of the saved list: the message as every read shows it, the conversation the reader reads it in (a thread reply's parent, with
/// <paramref name="ThreadId"/> the thread), when it was saved and its pending reminder.
/// </summary>
internal sealed record SavedItem(MessageEntry Message, Guid ConversationId, Guid? ThreadId, DateTimeOffset SavedAt, DateTimeOffset? RemindAt);

/// <summary>A page of the saved list and the opaque cursor of the next one (<see langword="null"/> at the end).</summary>
internal sealed record SavedPage(IReadOnlyList<SavedItem> Items, string? Next, string Epoch);

/// <summary>The outcome of the save statement.</summary>
internal enum SavedWrite
{
    Saved = 0,
    MessageGone = 1,
    LimitReached = 2,
}

/// <summary>The result of the save statement: whether anything changed and the pending reminder afterwards.</summary>
internal readonly record struct SavedWriteResult(SavedWrite Outcome, bool Changed, DateTimeOffset? RemindAt);
