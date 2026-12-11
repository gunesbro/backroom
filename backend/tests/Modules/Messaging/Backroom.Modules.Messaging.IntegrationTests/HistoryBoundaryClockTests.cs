using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The boundary moves with time even while a conversation's boundary is cached (docs/contracts/phase-2.md, "Server details (step 20, history boundary)"):
/// as soon as the visible-from moment passes the first visible message, the next read hides it, well inside the cache's 60 seconds.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class HistoryBoundaryClockTests(PostgresDatabase database, KeycloakRealm keycloak) : HistoryBoundaryTestBase(database, keycloak)
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    protected override TimeProvider? Clock => _time;

    [Fact]
    public async Task ListMessages_WhenTimePassesTheFirstVisibleMessageWhileCached_HidesItAtOnceAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var first = await SendIdAsync(organizationId, channelId, Alice, "first");
        _time.Advance(TimeSpan.FromSeconds(30));
        var second = await SendIdAsync(organizationId, channelId, Alice, "second");
        Limits.Set(organizationId, Days);

        // Ten seconds before the first message leaves the window: both are visible, and the boundary is now cached.
        _time.Advance(TimeSpan.FromDays(Days) - TimeSpan.FromSeconds(40));
        Ids(await PageAsync(organizationId, channelId, Bob)).Should().Equal(second, first);

        _time.Advance(TimeSpan.FromSeconds(20));
        var page = await PageAsync(organizationId, channelId, Bob);

        Ids(page).Should().Equal(second);
        page["historyBoundaryReached"]!.GetValue<bool>().Should().BeTrue();
        page.ToJsonString().Should().NotContain("\"first\"");
    }
}
