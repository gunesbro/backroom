using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A person's prefs of one conversation as clients see them. <paramref name="MutedUntil"/> is an ISO 8601 time, the string <c>forever</c> or
/// <see langword="null"/> (no mute in force).
/// </summary>
[MessagePackObject]
public sealed record SidebarPrefsPayload(
    [property: Key("starred")] bool Starred,
    [property: Key("muted")] bool Muted,
    [property: Key("mutedUntil")] string? MutedUntil,
    [property: Key("hidden")] bool Hidden,
    [property: Key("sectionId")] Guid? SectionId);
