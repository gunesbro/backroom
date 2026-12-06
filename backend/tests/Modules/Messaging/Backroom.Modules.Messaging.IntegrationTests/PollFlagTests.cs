using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>With <c>Features:Polls</c> off (the default) the poll routes answer 404 and change nothing; message reads carry no poll kind.</summary>
[Collection(CellCollection.Name)]
public sealed class PollFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private static readonly string[] s_options = ["Pizza", "Sushi"];
    private static readonly int[] s_oneOption = [1];

    [Fact]
    public async Task EveryPollRoute_WhenTheFlagIsOff_IsNotFoundAndChangesNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var messageId = (await SendMessageAsync(organizationId, channelId, Alice, "untouched"))["id"]!.GetValue<Guid>();
        var root = $"/api/v1/orgs/{organizationId}";

        using var create = await PostAsync(
            $"{root}/conversations/{channelId}/polls", Alice, new { clientMessageId = Guid.NewGuid(), question = "Lunch?", options = s_options });
        using var get = await GetAsync($"{root}/polls/{messageId}", Alice);
        using var vote = await SendAsync(HttpMethod.Put, $"{root}/polls/{messageId}/vote", Alice, new { optionIds = s_oneOption });
        using var unvote = await SendAsync(HttpMethod.Delete, $"{root}/polls/{messageId}/vote", Alice, null);
        using var close = await PostAsync($"{root}/polls/{messageId}/close", Alice, new { });
        using var voters = await GetAsync($"{root}/polls/{messageId}/options/1/voters", Alice);

        foreach (var response in new[] { create, get, vote, unvote, close, voters })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.polls_unavailable");
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.polls WHERE org_id = $1", organizationId)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE org_id = $1", organizationId)).Should().Equal(1L);
        Publisher.Polls.Should().BeEmpty();
    }

    [Fact]
    public async Task Read_WhenTheFlagIsOff_CarriesNoKindEvenForAStoredPollAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var messageId = (await SendMessageAsync(organizationId, channelId, Alice, "Lunch?"))["id"]!.GetValue<Guid>();
        await ExecuteAsync("UPDATE messaging.messages SET kind = 'poll' WHERE id = $1", messageId);

        using var page = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);

        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("\"kind\"");
    }
}
