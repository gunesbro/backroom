using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// With <c>Features:SavedItems</c> off (the default) the saved routes answer <c>404 messaging.saved_items_unavailable</c>, message reads carry no
/// <c>saved</c> and nothing is announced; stored rows stay (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)").
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    [Fact]
    public async Task Routes_WithTheFlagOff_AnswerUnavailableAndReadsCarryNoSavedAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = (await SendMessageAsync(organizationId, channelId, Alice, "hello"))["id"]!.GetValue<Guid>();
        await ExecuteAsync("INSERT INTO messaging.saved_items (org_id, account_id, message_id, created_at) VALUES ($1, $2, $3, now())", organizationId, bobId, messageId);

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Put, $"saved/{messageId}", null),
            (HttpMethod.Put, $"saved/{messageId}", new { remindAt = (string?)null }),
            (HttpMethod.Delete, $"saved/{messageId}", null),
            (HttpMethod.Get, "saved", null),
            (HttpMethod.Get, "saved?tab=reminders", null),
        })
        {
            using var response = await SendAsync(method, $"/api/v1/orgs/{organizationId}/{path}", Bob, body);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, path);
            (await ErrorCodeAsync(response)).Should().Be("messaging.saved_items_unavailable", path);
        }

        using var page = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Bob);
        (await ReadJsonAsync(page))["items"]![0]!["saved"].Should().BeNull("a stored row does not show with the flag off");
        (await SavedRowsAsync(organizationId, bobId, messageId)).Should().Be(1, "stored rows stay");
        Publisher.SavedChanges.Should().BeEmpty();
    }

    private async Task<long> SavedRowsAsync(Guid organizationId, Guid accountId, Guid messageId) =>
        (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2 AND message_id = $3", organizationId, accountId, messageId))[0]!;
}
