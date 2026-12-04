using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The caller's own prefs of a conversation (docs/contracts/phase-2.md, "Server details (step 17)"). <paramref name="MutedUntil"/> is an ISO 8601 time,
/// <c>forever</c> or <see langword="null"/>; <paramref name="Muted"/> is true while a mute is in force.
/// </summary>
public sealed record PrefsResponse(bool Starred, bool Muted, string? MutedUntil, bool Hidden, Guid? SectionId);

/// <summary>
/// A sidebar section. <paramref name="Id"/> is the section's id for a personal one and <c>channels</c> / <c>dms</c> for the two fixed ones, whose
/// <paramref name="Name"/> is <see langword="null"/>. <paramref name="MaxItems"/> is <see langword="null"/> for all.
/// </summary>
public sealed record SectionResponse(
    string Id, string Kind, string? Name, double Position, bool Collapsed, string Show, string Sort, int? MaxItems);

/// <summary>The caller's sections, fixed ones included, by position.</summary>
public sealed record SectionsResponse(IReadOnlyList<SectionResponse> Items);

/// <summary>The sections a sync page carries (the delta's last page and the snapshot's first).</summary>
internal static class SectionsOnSync
{
    public static IReadOnlyList<SectionResponse>? Of(IReadOnlyList<Application.Sidebar.SidebarSection>? sections) =>
        sections is null ? null : [.. sections.Select(MessagingEndpoints.ToResponse)];
}
