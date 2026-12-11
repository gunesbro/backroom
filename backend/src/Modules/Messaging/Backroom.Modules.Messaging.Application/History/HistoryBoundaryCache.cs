using System.Collections.Concurrent;

namespace Backroom.Modules.Messaging.Application.History;

/// <summary>
/// The per-node copy of conversations' boundaries (docs/contracts/phase-2.md, flow 12, "Visible from and the boundary"): at most <see cref="MaxEntries"/>
/// conversations, each kept for <see cref="MaxAge"/> at the longest. When it is full it drops the expired entries first, then the oldest tenth.
/// <para>
/// An entry is used only while it is still exact, so the expiry bounds memory, not correctness: it belongs to the day count it was computed for (a plan
/// change computes it again, whichever node applied the change), and it is computed again as soon as the visible-from moment passes the earliest message
/// the probe saw at or after it (the boundary would move). Until then no message the entry shows has become hidden: the boundary message is still visible
/// and every other one has a higher number.
/// </para>
/// </summary>
internal sealed class HistoryBoundaryCache(TimeProvider timeProvider)
{
    public const int MaxEntries = 50_000;

    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<(Guid OrganizationId, Guid ConversationId), Entry> _entries = new();

    public int Count => _entries.Count;

    public bool TryGet(Guid organizationId, Guid conversationId, int days, DateTimeOffset visibleFrom, out BoundaryProbe probe)
    {
        if (_entries.TryGetValue((organizationId, conversationId), out var entry)
            && entry.Expires > timeProvider.GetUtcNow()
            && entry.Days == days
            && (entry.Probe.FirstVisibleAt is not { } first || visibleFrom <= first))
        {
            probe = entry.Probe;
            return true;
        }

        probe = null!;
        return false;
    }

    public void Set(Guid organizationId, Guid conversationId, int days, BoundaryProbe probe)
    {
        var now = timeProvider.GetUtcNow();
        var key = (organizationId, conversationId);
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(key))
        {
            Trim(now);
        }

        _entries[key] = new Entry(days, probe, now + MaxAge);
    }

    private void Trim(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            if (entry.Expires <= now)
            {
                _entries.TryRemove(key, out _);
            }
        }

        // Still full: every entry is live, so drop the oldest tenth.
        if (_entries.Count >= MaxEntries)
        {
            foreach (var (key, _) in _entries.OrderBy(pair => pair.Value.Expires).Take(MaxEntries / 10))
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private sealed record Entry(int Days, BoundaryProbe Probe, DateTimeOffset Expires);
}
