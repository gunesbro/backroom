namespace Backroom.Modules.Messaging.Application.Sidebar;

/// <summary>
/// A person's sidebar prefs and sections in the current unit of work, which row-level security limits to the entered organization; every statement
/// names the account it works for, never one taken from a request (docs/contracts/phase-2.md, "Server details (step 17)").
/// </summary>
internal interface ISidebarStore
{
    /// <summary>
    /// Applies the patch to the account's prefs of the conversation (a row is created on the first change) in one statement and removes the row if
    /// everything is back at its default. <see langword="null"/> if the conversation does not exist. <paramref name="now"/> decides which mutes have run out.
    /// </summary>
    Task<PrefsResult?> ApplyPrefsAsync(
        Guid organizationId, Guid accountId, Guid conversationId, PrefsPatch patch, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Takes the locks a prefs write needs, each as a statement of its own so that the statements after it read what the lock holders committed: a share lock
    /// on the conversation row (a membership change holds it exclusively, so a prefs row cannot be written after the membership closed) and, with
    /// <paramref name="lockSections"/>, the person's sidebar lock (a section delete holds it, so a section cannot go between the check and the write).
    /// </summary>
    Task LockForPrefsAsync(Guid organizationId, Guid accountId, Guid conversationId, bool lockSections, CancellationToken cancellationToken);

    /// <summary>
    /// The other open members of the account's DMs and group DMs, at most <paramref name="limit"/> distinct account ids in account id order, in one statement.
    /// </summary>
    Task<IReadOnlyList<Guid>> ListDirectPartnersAsync(Guid organizationId, Guid accountId, int limit, CancellationToken cancellationToken);

    /// <summary>The stored prefs of the account for the conversations among <paramref name="conversationIds"/>, in one statement; conversations without a row are absent.</summary>
    Task<IReadOnlyDictionary<Guid, StoredPrefs>> GetPrefsAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, CancellationToken cancellationToken);

    /// <summary>The conversations among <paramref name="conversationIds"/> the account has muted at <paramref name="now"/>, in one statement.</summary>
    Task<IReadOnlySet<Guid>> GetMutedAsync(
        Guid organizationId, Guid accountId, IReadOnlyCollection<Guid> conversationIds, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Whether the account has a personal section with this id.</summary>
    Task<bool> HasCustomSectionAsync(Guid organizationId, Guid accountId, Guid sectionId, CancellationToken cancellationToken);

    /// <summary>The account's stored sections (at most 52: 50 personal and the two fixed ones), unordered.</summary>
    Task<IReadOnlyList<SidebarSection>> ListSectionsAsync(Guid organizationId, Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a personal section under the account's advisory lock; <see langword="null"/> if the account already has <paramref name="limit"/>.
    /// Without a position it goes after the highest one the account has (the fixed sections' defaults count).
    /// </summary>
    Task<SidebarSection?> CreateSectionAsync(
        Guid organizationId, Guid accountId, Guid sectionId, string name, double? position, int limit, CancellationToken cancellationToken);

    /// <summary>Applies the patch to a personal section; <see langword="null"/> if the account has none with this id.</summary>
    Task<SidebarSection?> UpdateSectionAsync(Guid organizationId, Guid accountId, Guid sectionId, SectionPatch patch, CancellationToken cancellationToken);

    /// <summary>
    /// Applies the patch to a fixed section, creating its row from <paramref name="defaults"/> (with the patch applied) when there is none.
    /// </summary>
    Task<SidebarSection> UpdateBuiltInSectionAsync(
        Guid organizationId, Guid accountId, Guid newId, SidebarSection defaults, SectionPatch patch, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes a personal section and, in the same statement, clears the section of the account's prefs that named it (prefs that are then all default
    /// are removed); <see langword="false"/> if the account has no such section.
    /// </summary>
    Task<bool> DeleteSectionAsync(Guid organizationId, Guid accountId, Guid sectionId, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The stored prefs after a change, with the conversation's newest message number (which decides whether it is still hidden).</summary>
internal sealed record PrefsResult(StoredPrefs Stored, long LastMessageSeq);
