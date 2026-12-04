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

    /// <summary>The most accounts <see cref="FindActiveByNamePrefixAsync"/> returns.</summary>
    public const int MaxNameMatches = 200;

    /// <summary>The longest query <see cref="FindActiveByNamePrefixAsync"/> accepts, in characters.</summary>
    public const int MaxNameQueryLength = 100;

    /// <summary>
    /// The active members of the entered organization whose display name starts with <paramref name="query"/> or has a word that does, folded like
    /// search: case-insensitive, and <c>İ</c>, <c>I</c>, <c>ı</c> and <c>i</c> are one letter. At most <see cref="MaxNameMatches"/> account ids in account
    /// id order, in one statement in the current unit of work. A blank query, or one longer than <see cref="MaxNameQueryLength"/>, matches nobody.
    /// Every active member may see these names (the member list shows them); the ids are a filter for the caller, never an answer to a client.
    /// </summary>
    Task<IReadOnlyList<Guid>> FindActiveByNamePrefixAsync(string query, CancellationToken cancellationToken);
}
