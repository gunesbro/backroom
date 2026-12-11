using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Backroom.Modules.Messaging.Application.History;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The node's boundary cache (docs/contracts/phase-2.md, "Server details (step 20, history boundary)"): an entry is used only while it is exact (same days,
/// the first visible message still visible) and for at most 60 seconds, and the cache never holds more than 50,000 entries. No database.
/// </summary>
public sealed class HistoryBoundaryCacheTests
{
    private static readonly Guid s_organization = Guid.CreateVersion7();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));

    private DateTimeOffset VisibleFrom => _clock.GetUtcNow().AddDays(-14);

    [Fact]
    public void TryGet_UntilTheVisibleFromMomentPassesTheFirstVisibleMessage_ReusesTheEntry()
    {
        var cache = new HistoryBoundaryCache(_clock);
        var conversation = Guid.CreateVersion7();
        var probe = new BoundaryProbe(5, VisibleFrom.AddSeconds(30), HiddenExist: true);
        cache.Set(s_organization, conversation, 14, probe);

        _clock.Advance(TimeSpan.FromSeconds(29));
        cache.TryGet(s_organization, conversation, 14, VisibleFrom, out var reused).Should().BeTrue();
        reused.Should().Be(probe);

        _clock.Advance(TimeSpan.FromSeconds(2));
        cache.TryGet(s_organization, conversation, 14, VisibleFrom, out _).Should().BeFalse("the boundary message has become hidden, so the boundary moves");
    }

    [Fact]
    public void TryGet_WhenTheDaysChange_ComputesAgain()
    {
        var cache = new HistoryBoundaryCache(_clock);
        var conversation = Guid.CreateVersion7();
        cache.Set(s_organization, conversation, 14, new BoundaryProbe(5, VisibleFrom.AddDays(1), HiddenExist: true));

        cache.TryGet(s_organization, conversation, 30, _clock.GetUtcNow().AddDays(-30), out _).Should().BeFalse();
        cache.TryGet(Guid.CreateVersion7(), conversation, 14, VisibleFrom, out _).Should().BeFalse("entries belong to their organization");
    }

    [Fact]
    public void TryGet_AfterSixtySeconds_ComputesAgain()
    {
        var cache = new HistoryBoundaryCache(_clock);
        var conversation = Guid.CreateVersion7();
        cache.Set(s_organization, conversation, 14, new BoundaryProbe(5, null, HiddenExist: true));

        _clock.Advance(TimeSpan.FromSeconds(59));
        cache.TryGet(s_organization, conversation, 14, VisibleFrom, out _).Should().BeTrue("everything hidden stays hidden while the days are the same");
        _clock.Advance(TimeSpan.FromSeconds(1));
        cache.TryGet(s_organization, conversation, 14, VisibleFrom, out _).Should().BeFalse();
    }

    [Fact]
    public void Set_WhenFull_DropsExpiredEntriesFirstThenTheOldestTenth()
    {
        var cache = new HistoryBoundaryCache(_clock);
        var probe = new BoundaryProbe(1, null, HiddenExist: false);
        var first = Guid.CreateVersion7();
        cache.Set(s_organization, first, 14, probe);
        _clock.Advance(TimeSpan.FromSeconds(1));
        for (var i = 1; i < HistoryBoundaryCache.MaxEntries; i++)
        {
            cache.Set(s_organization, Guid.CreateVersion7(), 14, probe);
        }

        cache.Count.Should().Be(HistoryBoundaryCache.MaxEntries);
        var newest = Guid.CreateVersion7();
        cache.Set(s_organization, newest, 14, probe);

        cache.Count.Should().Be(HistoryBoundaryCache.MaxEntries - (HistoryBoundaryCache.MaxEntries / 10) + 1);
        cache.TryGet(s_organization, first, 14, VisibleFrom, out _).Should().BeFalse("the oldest entry goes first");
        cache.TryGet(s_organization, newest, 14, VisibleFrom, out _).Should().BeTrue();

        // Once entries expire, a full cache drops those and keeps the live ones.
        _clock.Advance(TimeSpan.FromSeconds(61));
        var live = Guid.CreateVersion7();
        cache.Set(s_organization, live, 14, probe);
        for (var i = cache.Count; i < HistoryBoundaryCache.MaxEntries; i++)
        {
            cache.Set(s_organization, Guid.CreateVersion7(), 14, probe);
        }

        cache.Set(s_organization, Guid.CreateVersion7(), 14, probe);
        cache.TryGet(s_organization, live, 14, VisibleFrom, out _).Should().BeTrue();
        cache.Count.Should().BeLessThan(HistoryBoundaryCache.MaxEntries);
    }
}
