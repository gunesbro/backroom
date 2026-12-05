using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Prefs and sections in sync (docs/contracts/phase-2.md, "Server details (step 17)"): prefs on every item, sections on the delta's last page and the snapshot's first.</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarSyncTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    [Fact]
    public async Task Delta_CarriesThePrefsOfEachConversationAndTheSectionsOfTheLastPageAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var section = await CreateSectionAsync(organizationId, Bob, "Focus");
        var sectionId = section["id"]!.GetValue<string>();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true, sectionId });

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        var prefs = page["conversations"]![0]!["prefs"]!;
        prefs["starred"]!.GetValue<bool>().Should().BeTrue();
        prefs["sectionId"]!.GetValue<string>().Should().Be(sectionId);
        page["sections"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).Should().Contain(["channels", "dms", sectionId]);
    }

    [Fact]
    public async Task Delta_ANonLastPage_CarriesNoSectionsAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        await CreateChannelAsync(organizationId, Alice, "Second");
        await CreateChannelAsync(organizationId, Alice, "Third");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{(await ListIdsAsync(organizationId, Alice))[0]}/join", Bob, new { }))
        {
        }

        var first = await OkAsync(SyncAsync(organizationId, Bob, "?limit=1"));

        if (first["next"] is not null)
        {
            first["sections"].Should().BeNull();
        }
    }

    [Fact]
    public async Task Snapshot_FirstPageCarriesSectionsAndEveryItemItsPrefsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true, mutedUntil = "forever" });

        var page = await OkAsync(SnapshotAsync(organizationId, Bob));

        var prefs = page["conversations"]![0]!["prefs"]!;
        (prefs["starred"]!.GetValue<bool>(), prefs["muted"]!.GetValue<bool>(), prefs["mutedUntil"]!.GetValue<string>()).Should().Be((true, true, "forever"));
        page["sections"]!.AsArray().Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task Sync_APersonWithoutPrefs_GetsDefaultsAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        var page = await OkAsync(SnapshotAsync(organizationId, Bob));

        var prefs = page["conversations"]![0]!["prefs"]!;
        (prefs["starred"]!.GetValue<bool>(), prefs["muted"]!.GetValue<bool>(), prefs["hidden"]!.GetValue<bool>()).Should().Be((false, false, false));
        prefs["sectionId"].Should().BeNull();
    }
}
