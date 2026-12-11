using System.Collections.Concurrent;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Application.Limits;

/// <summary>
/// The per-node copy of the organizations' plan limits behind <see cref="IOrganizationLimits"/>: at most <see cref="MaxEntries"/>
/// organizations, each kept for <see cref="IOrganizationLimits.MaxStaleness"/> at the longest (never longer than the 60 seconds the contract
/// allows). When it is full it drops the expired entries first, then the oldest ones. A change applied by this node removes the entry at once.
/// </summary>
internal sealed class OrganizationLimitsCache(TimeProvider timeProvider)
{
    public const int MaxEntries = 10_000;

    private readonly ConcurrentDictionary<Guid, (PlanLimits Limits, DateTimeOffset Expires)> _entries = new();

    public bool TryGet(Guid organizationId, out PlanLimits limits)
    {
        if (_entries.TryGetValue(organizationId, out var entry) && entry.Expires > timeProvider.GetUtcNow())
        {
            limits = entry.Limits;
            return true;
        }

        limits = PlanLimits.Unlimited;
        return false;
    }

    public void Set(Guid organizationId, PlanLimits limits)
    {
        var now = timeProvider.GetUtcNow();
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(organizationId))
        {
            Trim(now);
        }

        _entries[organizationId] = (limits, now + IOrganizationLimits.MaxStaleness);
    }

    public void Invalidate(Guid organizationId) => _entries.TryRemove(organizationId, out _);

    public int Count => _entries.Count;

    private void Trim(DateTimeOffset now)
    {
        foreach (var (id, entry) in _entries)
        {
            if (entry.Expires <= now)
            {
                _entries.TryRemove(id, out _);
            }
        }

        // Still full: every entry is live, so drop the oldest tenth.
        if (_entries.Count >= MaxEntries)
        {
            foreach (var (id, _) in _entries.OrderBy(pair => pair.Value.Expires).Take(MaxEntries / 10))
            {
                _entries.TryRemove(id, out _);
            }
        }
    }
}
