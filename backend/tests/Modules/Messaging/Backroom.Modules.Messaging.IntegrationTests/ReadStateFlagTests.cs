using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// With <c>Features:ReadState</c> off (the default) the read state, mark all read and seen routes answer 404, the conversation list carries
/// no read state or epoch, and a send writes no read state.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ReadStateFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    [Fact]
    public async Task RoutesListAndSend_WhenTheFlagIsOff_AreUnavailableAndWriteNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var messageId = (await SendMessageAsync(organizationId, channelId, Alice, "untouched"))["id"]!.GetValue<Guid>();

        using var put = await SendAsync(
            HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{channelId}/read-state", Alice, new { epoch = "7", lastReadSeq = 1, version = 0, mode = "auto" });
        using var markAll = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Alice, new { });
        using var seen = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Alice);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Alice);

        foreach (var response in new[] { put, markAll, seen })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.read_state_unavailable");
        }

        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await list.Content.ReadAsStringAsync(CancellationToken);
        body.Should().NotContain("readState").And.NotContain("epoch");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.read_states WHERE conversation_id = $1", channelId)).Should().Equal(0L);
        Publisher.ReadStates.Should().BeEmpty();
    }
}
