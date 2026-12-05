using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>With <c>Features:SidebarPrefs</c> off the endpoints answer 404, the list ignores the filters and carries no prefs, and stored rows stay.</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    protected override bool SidebarPrefsEnabled => false;

    private static async Task AssertUnavailableAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadJsonAsync(response))["code"]!.GetValue<string>().Should().Be("messaging.sidebar_prefs_unavailable");
    }

    [Fact]
    public async Task Endpoints_WithTheFlagOff_AnswerNotFoundAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        await AssertUnavailableAsync(PutPrefsAsync(organizationId, channelId, Bob, new { starred = true }));
        await AssertUnavailableAsync(SectionsAsync(organizationId, Bob));
        await AssertUnavailableAsync(PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name = "x" }));
        await AssertUnavailableAsync(PatchSectionAsync(organizationId, "channels", Bob, new { collapsed = true }));
        await AssertUnavailableAsync(DeleteSectionAsync(organizationId, Guid.NewGuid().ToString(), Bob));
    }

    [Fact]
    public async Task List_WithTheFlagOff_IgnoresFiltersAndCarriesNoPrefsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");

        using var response = await ListAsync(organizationId, Alice, "?filter=starred&q=zzz&kind=dm");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await ReadJsonAsync(response);

        page["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>()).Should().BeEquivalentTo([channelId, other]);
        page["items"]!.AsArray().Should().OnlyContain(item => item!["prefs"] == null);
    }

    [Fact]
    public async Task List_WithTheFlagOff_CarriesNeitherLastMessageAtNorPreviewAndIgnoresKindDirectAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await SendMessageAsync(organizationId, channelId, Alice, "visible only to members");

        foreach (var query in new[] { string.Empty, "?kind=direct", "?archived=false" })
        {
            using var response = await ListAsync(organizationId, Alice, query);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var item = (await ReadJsonAsync(response))["items"]!.AsArray().Single()!;
            item.AsObject().ContainsKey("preview").Should().BeFalse();
            item.AsObject().ContainsKey("lastMessageAt").Should().BeFalse();
        }
    }

    [Fact]
    public async Task Sync_WithTheFlagOff_CarriesNoPrefsAndNoSectionsAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        var delta = await OkAsync(SyncAsync(organizationId, Bob));
        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob));

        delta["conversations"]![0]!["prefs"].Should().BeNull();
        delta["sections"].Should().BeNull();
        snapshot["conversations"]![0]!["prefs"].Should().BeNull();
        snapshot["sections"].Should().BeNull();
    }
}
