namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// Display names of the entered organization's active members, for modules that write a name into text they derive
/// (Messaging: the plain text of a mention). Every active member may see these names (the member list shows them).
/// </summary>
public interface IMemberNames
{
    /// <summary>The most accounts <see cref="FindActiveAsync"/> looks up at once.</summary>
    public const int MaxAccountsPerLookup = 100;

    /// <summary>
    /// The display names of the accounts among <paramref name="accountIds"/> (at most <see cref="MaxAccountsPerLookup"/>)
    /// that are active members, in one statement in the current unit of work; an account that is not an active member
    /// is left out.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> FindActiveAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);

    /// <summary>The most accounts <see cref="FilterActiveByNamePrefixAsync"/> looks at once.</summary>
    public const int MaxAccountsPerNameFilter = 1000;

    /// <summary>The longest query <see cref="FilterActiveByNamePrefixAsync"/> accepts, in characters.</summary>
    public const int MaxNameQueryLength = 100;

    /// <summary>
    /// The accounts among <paramref name="accountIds"/> (at most <see cref="MaxAccountsPerNameFilter"/>) that are active members whose display name starts
    /// with <paramref name="query"/> or has a word that does, folded like search: case-insensitive for every letter (Turkish ones included), NFC, words split
    /// at spaces and hyphens, and <c>İ</c>, <c>I</c>, <c>ı</c> and <c>i</c> are one letter. One statement in the current unit of work; the answer is a subset of
    /// the ids given, so a caller that names its candidates never loses one to a cap. A blank query, or one longer than <see cref="MaxNameQueryLength"/>,
    /// matches nobody. Every active member may see these names (the member list shows them); the ids are a filter for the caller, never an answer to a client.
    /// </summary>
    Task<IReadOnlyList<Guid>> FilterActiveByNamePrefixAsync(IReadOnlyCollection<Guid> accountIds, string query, CancellationToken cancellationToken);
}
