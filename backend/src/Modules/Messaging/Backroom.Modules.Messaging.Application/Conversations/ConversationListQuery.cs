namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>The filters of the conversation list (docs/contracts/phase-2.md, "Server details (step 17)"); only with <c>Features:SidebarPrefs</c>.</summary>
internal static class ConversationFilters
{
    public const string Unread = "unread";
    public const string Starred = "starred";
    public const string Muted = "muted";
    public const string Groups = "groups";
    public const string People = "people";

    /// <summary>A value of <c>kind</c> (not a conversation kind): DMs and group DMs together.</summary>
    public const string DirectKind = "direct";

    public static bool IsKnown(string? filter) =>
        filter is Unread or Starred or Muted or Groups or People;
}

/// <summary>
/// One page of the caller's conversations to read. <paramref name="Count"/> is the page size plus one; the keyset is <paramref name="AfterSortAt"/> and
/// <paramref name="AfterId"/>. <paramref name="WithPrefs"/> (<c>Features:SidebarPrefs</c>) adds the prefs and leaves hidden conversations out of the default list;
/// <paramref name="Filter"/> (one of <see cref="ConversationFilters"/>), <paramref name="Kind"/> and <paramref name="ParticipantIds"/> (the DMs with one of these
/// people in them) narrow it. <paramref name="Now"/> decides which mutes are in force.
/// </summary>
internal sealed record ConversationListQuery(
    Guid OrganizationId,
    Guid AccountId,
    bool Archived,
    DateTimeOffset AfterSortAt,
    Guid AfterId,
    int Count,
    bool WithReadState,
    bool WithParticipants,
    bool WithPrefs,
    string? Filter,
    string? Kind,
    IReadOnlyList<Guid>? ParticipantIds,
    DateTimeOffset Now,
    DateTimeOffset? VisibleFrom = null);
