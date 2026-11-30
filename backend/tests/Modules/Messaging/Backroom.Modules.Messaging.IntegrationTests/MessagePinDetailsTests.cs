using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Owner decision of 2026-11-30 (docs/contracts/phase-2.md, flow 2 "Pins and saved messages"): members see who pinned a message and when. Every read of a message
/// carries <c>pinned: { by, at }</c> or <c>null</c> (a tombstone <c>null</c>), the pins list reuses it, <c>PinChanged</c> carries it, and nothing of it reaches
/// people who cannot read the message.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class MessagePinDetailsTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private static readonly string s_epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    protected override bool MessageEditEnabled => true;

    protected override bool RichTextEnabled => true;

    protected override bool MessagePinsEnabled => true;

    [Fact]
    public async Task Reads_OfAPinnedAndAnUnpinnedMessage_CarryWhoPinnedAndWhenOrNullAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var plain = await SendAsync(organizationId, channelId, "plain");
        var pinned = await SendAsync(organizationId, channelId, "pinned");
        using (await PinAsync(organizationId, pinned, Alice))
        {
        }

        var path = $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages";
        foreach (var url in new[] { path, $"{path}?epoch={s_epoch}&changed_after=0", $"{path}?around={pinned}" })
        {
            var page = await GetJsonAsync(url, Alice);
            var items = page["items"]!.AsArray();
            var pin = items.Single(item => item!["id"]!.GetValue<Guid>() == pinned)!["pinned"]!;
            pin["by"]!.GetValue<Guid>().Should().Be(alice, url);
            pin["at"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
            var unpinned = items.Single(item => item!["id"]!.GetValue<Guid>() == plain)!.AsObject();
            unpinned.ContainsKey("pinned").Should().BeTrue("the flag is on, so the field is present");
            unpinned["pinned"].Should().BeNull();
        }
    }

    [Fact]
    public async Task SendAnswers_CarryThePinStateAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var clientId = Guid.NewGuid();
        var sent = await SendMessageAsync(organizationId, channelId, Alice, "hello", clientId);
        var messageId = sent["id"]!.GetValue<Guid>();
        sent.AsObject().ContainsKey("pinned").Should().BeTrue();
        sent["pinned"].Should().BeNull();
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        var repeat = await SendMessageAsync(organizationId, channelId, Alice, "hello", clientId);

        repeat["pinned"]!["by"]!.GetValue<Guid>().Should().Be(alice);
    }

    [Fact]
    public async Task EditAnswer_CarriesThePinStateAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var messageId = await SendAsync(organizationId, channelId, "hello");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using var edit = await SendAsync(
            HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice,
            new { blocks = new[] { new { type = "paragraph", children = new[] { new { type = "text", text = "edited" } } } } });

        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync(CancellationToken));
        (await ReadJsonAsync(edit))["pinned"]!["by"]!.GetValue<Guid>().Should().Be(alice);
    }

    [Fact]
    public async Task Read_OfATombstone_CarriesNullAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "pinned then deleted");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null))
        {
        }

        var page = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);

        var tombstone = page["items"]![0]!.AsObject();
        tombstone["deletedAt"].Should().NotBeNull();
        tombstone.ContainsKey("pinned").Should().BeTrue();
        tombstone["pinned"].Should().BeNull();
    }

    [Fact]
    public async Task Read_OfATombstoneThatStillHasAPinRow_CarriesNullAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "pinned then deleted");
        await ExecuteAsync(
            "INSERT INTO messaging.pins (org_id, conversation_id, message_id, pinned_by, pinned_at) VALUES ($1, $2, $3, $4, now())",
            organizationId, channelId, messageId, await AccountAsync(Alice));
        await DeleteAsync(channelId, messageId);

        var page = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);

        var tombstone = page["items"]![0]!.AsObject();
        tombstone["deletedAt"].Should().NotBeNull();
        tombstone["pinned"].Should().BeNull("a tombstone never shows a pin, even if a stray row exists");
    }

    [Fact]
    public async Task PinList_ItemsCarryThePinnerAndTheTimeNewestFirstAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await SendAsync(HttpMethod.Post, $"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, null))
        {
        }

        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var first = await SendAsync(organizationId, channelId, "first");
        var second = await SendAsync(organizationId, channelId, "second");
        using (await PinAsync(organizationId, first, Alice))
        {
        }

        using (await PinAsync(organizationId, second, Bob))
        {
        }

        var page = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins", Bob);

        var items = page["items"]!.AsArray();
        items.Select(item => item!["id"]!.GetValue<Guid>()).Should().Equal(second, first);
        items.Select(item => item!["pinned"]!["by"]!.GetValue<Guid>()).Should().Equal(bob, alice);
        items[0]!["pinned"]!["at"]!.GetValue<DateTimeOffset>().Should().BeAfter(items[1]!["pinned"]!["at"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    public async Task PinChanged_AfterAPinAndAnUnpin_CarriesThePinnerThenNullAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var messageId = await SendAsync(organizationId, channelId, "hello");

        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        using (await UnpinAsync(organizationId, messageId, Alice))
        {
        }

        Publisher.Pins.Select(pin => pin.Pinned?.By).Should().Equal(alice, null);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task Reads_ByAnAdminOutsideAPrivateChannel_NeverRevealThePinnerAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var alice = await AccountAsync(Alice);
        var privateChannel = await CreatePrivateChannelAsync(organizationId, Alice, "Secret");
        var messageId = await SendAsync(organizationId, privateChannel, "private words");
        using (await PinAsync(organizationId, messageId, Alice))
        {
        }

        var path = $"/api/v1/orgs/{organizationId}/conversations/{privateChannel}";
        foreach (var url in new[] { $"{path}/messages", $"{path}/messages?around={messageId}", $"{path}/pins", $"{path}/messages?epoch={s_epoch}&changed_after=0" })
        {
            using var response = await GetAsync(url, Bob);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, url);
            (await response.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(alice.ToString("D"), url);
        }

        using var write = await PinAsync(organizationId, messageId, Bob);
        write.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Publisher.Pins.Should().ContainSingle("only the first pin was announced");
    }

    private async Task<Guid> SendAsync(Guid organizationId, Guid channelId, string text) =>
        (await SendMessageAsync(organizationId, channelId, Alice, text))["id"]!.GetValue<Guid>();

    private Task<HttpResponseMessage> PinAsync(Guid organizationId, Guid messageId, string username) =>
        SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{messageId}/pin", username, null);

    private Task<HttpResponseMessage> UnpinAsync(Guid organizationId, Guid messageId, string username) =>
        SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}/pin", username, null);

    private async Task<JsonNode> GetJsonAsync(string path, string username)
    {
        using var response = await GetAsync(path, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path);
        return await ReadJsonAsync(response);
    }

    private async Task<(Guid OrganizationId, Guid ChannelId)> ChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        return (organizationId, await CreateChannelAsync(organizationId, Alice, "General"));
    }
}
