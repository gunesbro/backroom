namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// A person's prefs of one conversation as clients see them. <paramref name="MutedUntil"/> is the end of a mute in force (null for no mute
/// and for <paramref name="MutedForever"/>); <paramref name="Muted"/> is true while a mute is in force. <paramref name="Hidden"/> is true while
/// no message past the hide point exists.
/// </summary>
internal sealed record ConversationPrefs(Guid? SectionId, bool Starred, bool Muted, DateTimeOffset? MutedUntil, bool MutedForever, bool Hidden)
{
    /// <summary>No row: nothing set.</summary>
    public static readonly ConversationPrefs Default = new(null, false, false, null, false, false);
}
