namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// The row of <c>conversation_prefs</c> as stored; <paramref name="MutedUntil"/> is the end of a finite mute (possibly past), <paramref name="MutedForever"/>
/// a mute with no end.
/// </summary>
internal sealed record StoredPrefs(Guid? SectionId, bool Starred, long? HiddenUntilSeq, DateTimeOffset? MutedUntil, bool MutedForever)
{
    /// <summary>The prefs at <paramref name="now"/>, for a conversation whose newest message has the number <paramref name="lastMessageSeq"/>.</summary>
    public ConversationPrefs ToPrefs(long lastMessageSeq, DateTimeOffset now)
    {
        var inForce = MutedUntil is { } until && until > now;
        return new ConversationPrefs(
            SectionId, Starred, inForce || MutedForever, inForce ? MutedUntil : null, MutedForever,
            HiddenUntilSeq is { } hidden && lastMessageSeq <= hidden);
    }
}
