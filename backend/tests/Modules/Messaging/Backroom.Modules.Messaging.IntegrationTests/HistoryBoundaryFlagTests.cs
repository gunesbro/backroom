using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>With <c>Features:PlanLimits</c> off, a plan limit hides nothing and no read carries the boundary marker.</summary>
[Collection(CellCollection.Name)]
public sealed class HistoryBoundaryFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : HistoryBoundaryTestBase(database, keycloak)
{
    protected override bool PlanLimitsEnabled => false;

    [Fact]
    public async Task Reads_WhenTheFlagIsOff_IgnoreThePlanLimitAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var old = await SendIdAsync(organizationId, channelId, Alice, "old one");
        var recent = await SendIdAsync(organizationId, channelId, Alice, "new one");
        await AgeAsync(old);
        Limits.Set(organizationId, Days);

        var page = await PageAsync(organizationId, channelId, Bob);
        var around = await PageAsync(organizationId, channelId, Bob, $"?around={old}");
        var entry = await ConversationInListAsync(organizationId, channelId, Bob);
        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob));

        Ids(page).Should().Equal(recent, old);
        page["historyBoundary"].Should().BeNull();
        page["historyBoundaryReached"].Should().BeNull();
        Ids(around).Should().Equal(recent, old);
        around["historyBoundary"].Should().BeNull();
        entry["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(2);
        snapshot["conversations"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == channelId)!["historyBoundary"].Should().BeNull();
    }
}
