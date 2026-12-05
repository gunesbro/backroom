using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Presence.Contracts;

namespace Backroom.Modules.Presence.Infrastructure;

/// <summary>
/// <see cref="IAccountTimeZones"/>: the accounts are narrowed to active members of the organization of the current unit of work (one statement
/// under row-level security), then their <c>tz</c> is read from Valkey in one round trip. Nothing is logged.
/// </summary>
internal sealed class AccountTimeZones(IOrganizationMembershipCheck membership, PresenceStore store) : IAccountTimeZones
{
    public async Task<IReadOnlyDictionary<Guid, string>> ReadAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(accountIds.Count, IAccountTimeZones.MaxAccounts);
        var distinct = accountIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (distinct.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var members = await membership.SelectActiveMembersAsync(distinct, cancellationToken);
        return await store.ReadTimeZonesAsync(members, cancellationToken);
    }
}
