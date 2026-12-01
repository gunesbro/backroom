using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>With <c>Features:MessagePins</c> off (the default) the pin endpoints answer 404, nothing changes and the list is unavailable.</summary>
[Collection(CellCollection.Name)]
public sealed class MessagePinFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    [Fact]
    public async Task PutDeleteAndList_WhenTheFlagIsOff_AreNotFoundAndChangeNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var messageId = (await SendMessageAsync(organizationId, channelId, Alice, "untouched"))["id"]!.GetValue<Guid>();
        var path = $"/api/v1/orgs/{organizationId}/messages/{messageId}/pin";

        using var put = await SendAsync(HttpMethod.Put, path, Alice, null);
        using var delete = await SendAsync(HttpMethod.Delete, path, Alice, null);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins", Alice);

        foreach (var response in new[] { put, delete, list })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.pins_unavailable");
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.pins WHERE message_id = $1", messageId)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId)).Should().Equal(1L);
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(1L);
        Publisher.Pins.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_WhenTheFlagIsOff_CarriesNoPinEvenForAStoredOneAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var sent = await SendMessageAsync(organizationId, channelId, Alice, "has a stored pin");
        var messageId = sent["id"]!.GetValue<Guid>();
        await ExecuteAsync(
            "INSERT INTO messaging.pins (org_id, conversation_id, message_id, pinned_by, pinned_at) VALUES ($1, $2, $3, $4, now())",
            organizationId, channelId, messageId, await AccountAsync(Alice));

        using var page = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);
        using var around = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?around={messageId}", Alice);

        (await page.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("pinned");
        (await around.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("pinned");
        sent.AsObject().ContainsKey("pinned").Should().BeFalse("the send answer carries none either");
    }
}
