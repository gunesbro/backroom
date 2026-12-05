using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The off-hours check of DMs (docs/contracts/phase-2.md, "Server details (step 18)"): 22:00 to 07:00 in the other person's zone, answered per person without the zone.</summary>
[Collection(CellCollection.Name)]
public sealed class RecipientHoursTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    private async Task<JsonArray> HoursAsync(Guid organizationId, Guid dmId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{dmId}/recipient-hours", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadJsonAsync(response))["items"]!.AsArray();
    }

    [Fact]
    public async Task RecipientHours_AtNightWhereThePersonIs_WarnsAndNamesTheNextStartAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var dm = await DmAsync(organizationId, Alice, bob);
        Zones.Set(bob, "Europe/Istanbul");
        Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.Zero)); // 23:30 in Istanbul

        var items = await HoursAsync(organizationId, dm, Alice);

        items.Should().ContainSingle();
        items[0]!["accountId"]!.GetValue<Guid>().Should().Be(bob);
        items[0]!["outsideHours"]!.GetValue<bool>().Should().BeTrue();
        items[0]!["localTime"]!.GetValue<string>().Should().Be("23:30");
        items[0]!["nextStart"]!.GetValue<DateTimeOffset>().Should().Be(new DateTimeOffset(2026, 12, 11, 4, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task RecipientHours_InTheEarlyMorning_NamesTodaysStartAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var dm = await DmAsync(organizationId, Alice, bob);
        Zones.Set(bob, "Europe/Istanbul");
        Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 2, 0, 0, TimeSpan.Zero)); // 05:00

        var items = await HoursAsync(organizationId, dm, Alice);

        items[0]!["outsideHours"]!.GetValue<bool>().Should().BeTrue();
        items[0]!["nextStart"]!.GetValue<DateTimeOffset>().Should().Be(new DateTimeOffset(2026, 12, 10, 4, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task RecipientHours_DuringWorkingHours_HasNoWarningAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var dm = await DmAsync(organizationId, Alice, bob);
        Zones.Set(bob, "Europe/Istanbul");
        Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)); // 15:00

        var items = await HoursAsync(organizationId, dm, Alice);

        items[0]!["outsideHours"]!.GetValue<bool>().Should().BeFalse();
        items[0]!["localTime"]!.GetValue<string>().Should().Be("15:00");
        items[0]!["nextStart"].Should().BeNull();
    }

    [Fact]
    public async Task RecipientHours_WithoutAKnownZone_NeverWarnsAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var dm = await DmAsync(organizationId, Alice, bob);
        Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 23, 0, 0, TimeSpan.Zero));

        var withoutZone = await HoursAsync(organizationId, dm, Alice);
        Zones.Set(bob, "Not/AZone");
        var unreadable = await HoursAsync(organizationId, dm, Alice);

        foreach (var items in new[] { withoutZone, unreadable })
        {
            items[0]!["outsideHours"]!.GetValue<bool>().Should().BeFalse();
            items[0]!["localTime"].Should().BeNull();
            items[0]!["nextStart"].Should().BeNull();
        }
    }

    [Fact]
    public async Task RecipientHours_InAGroupDm_AnswersForEveryOtherOpenMemberByAccountIdAsync()
    {
        var (organizationId, _, alice, bob) = await ChannelWithBobAsync();
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        var group = await DmAsync(organizationId, Alice, bob, carol);
        Zones.Set(bob, "Europe/Istanbul");
        Zones.Set(carol, "America/New_York");
        Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.Zero)); // 23:30 Istanbul, 15:30 New York

        var items = await HoursAsync(organizationId, group, Alice);

        items.Select(item => item!["accountId"]!.GetValue<Guid>()).Should().Equal(new[] { bob, carol }.Order());
        items.Single(item => item!["accountId"]!.GetValue<Guid>() == bob)!["outsideHours"]!.GetValue<bool>().Should().BeTrue();
        items.Single(item => item!["accountId"]!.GetValue<Guid>() == carol)!["outsideHours"]!.GetValue<bool>().Should().BeFalse();
        items.Select(item => item!["accountId"]!.GetValue<Guid>()).Should().NotContain(alice);
    }
}
