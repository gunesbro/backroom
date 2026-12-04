namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// The flag <c>Features:SidebarPrefs</c> (docs/contracts/phase-2.md, "Server details (step 17)"). Off (the default outside development until the
/// gate passes): the prefs and sections endpoints answer <c>404 messaging.sidebar_prefs_unavailable</c>, the conversation list ignores its
/// <c>filter</c>, <c>kind</c> and <c>q</c> and carries no <c>prefs</c>, and sync carries no prefs and no sections; stored rows stay.
/// </summary>
internal sealed record SidebarPrefsFeature(bool Enabled)
{
    public const string Flag = "Features:SidebarPrefs";
}
