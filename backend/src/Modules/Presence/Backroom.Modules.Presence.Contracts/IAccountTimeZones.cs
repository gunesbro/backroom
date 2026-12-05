namespace Backroom.Modules.Presence.Contracts;

/// <summary>
/// The time zones people have set (the <c>tz</c> of the cell's copy of their status), for server-side rules that need a person's local time,
/// such as the off-hours check of docs/contracts/phase-2.md ("Server details (step 18)"). The zones are never part of any answer to a client:
/// callers turn them into a local time or an instant and drop them. Like <see cref="IPresenceReader"/> it runs in the current unit of work
/// and leaves out accounts that are not active members of that organization.
/// </summary>
public interface IAccountTimeZones
{
    /// <summary>The most accounts one call reads.</summary>
    public const int MaxAccounts = 200;

    /// <summary>
    /// The IANA time zone id of each of <paramref name="accountIds"/> that is an active member of the organization and has set one; the others
    /// are left out. At most <see cref="MaxAccounts"/> ids (<see cref="ArgumentOutOfRangeException"/> above).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> ReadAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken);
}
