namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// A partial change of a conversation's prefs; a <c>Set…</c> flag says that the field was in the request (<c>null</c> clears).
/// <see cref="MutedUntil"/> null with <see cref="SetMuted"/> clears the mute; <see cref="MutedForever"/> mutes with no end.
/// </summary>
internal sealed record PrefsPatch
{
    public bool SetStarred { get; init; }

    public bool Starred { get; init; }

    public bool SetHidden { get; init; }

    public bool Hidden { get; init; }

    public bool SetMuted { get; init; }

    public DateTimeOffset? MutedUntil { get; init; }

    public bool MutedForever { get; init; }

    public bool SetSection { get; init; }

    public Guid? SectionId { get; init; }
}
