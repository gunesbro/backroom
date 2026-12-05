namespace Backroom.Modules.Messaging.Application.Saved;

/// <summary>
/// A message the reader saved (<c>saved</c> on a message read). <paramref name="RemindAt"/> is the pending reminder, <see langword="null"/>
/// when there is none (none was set, it was cleared, or it has fired).
/// </summary>
internal sealed record SavedState(DateTimeOffset? RemindAt);
