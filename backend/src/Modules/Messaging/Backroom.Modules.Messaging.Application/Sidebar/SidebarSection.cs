namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>The kinds of sidebar section: personal ones and the two fixed ones.</summary>
internal static class SectionKinds
{
    public const string Custom = "custom";
    public const string Channels = "channels";
    public const string Dms = "dms";

    public static bool IsBuiltIn(string kind) => !string.Equals(kind, Custom, StringComparison.Ordinal);
}

/// <summary>
/// A sidebar section of one person (docs/contracts/phase-2.md, "Server details (step 17)"). <paramref name="Id"/> is the section's id for a personal one and the
/// kind (<c>channels</c>, <c>dms</c>) for a fixed one, so a fixed section is addressable before its row exists. <paramref name="Name"/> is null for a fixed section.
/// <paramref name="MaxItems"/> is null for all.
/// </summary>
internal sealed record SidebarSection(
    string Id, string Kind, string? Name, double Position, bool Collapsed, string Show, string Sort, int? MaxItems)
{
    public const string ShowAll = "all";
    public const string ShowUnread = "unread";
    public const string SortRecent = "recent";
    public const string SortName = "name";

    /// <summary>What a fixed section has without a row (and what its row starts from).</summary>
    public static SidebarSection DefaultFor(string kind) =>
        string.Equals(kind, SectionKinds.Channels, StringComparison.Ordinal)
            ? new SidebarSection(SectionKinds.Channels, SectionKinds.Channels, null, 0, false, ShowAll, SortRecent, null)
            : new SidebarSection(SectionKinds.Dms, SectionKinds.Dms, null, 1, false, ShowAll, SortRecent, 5);
}
