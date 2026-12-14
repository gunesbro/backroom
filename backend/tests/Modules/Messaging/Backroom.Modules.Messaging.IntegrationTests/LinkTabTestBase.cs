using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>A cell with every flag a message can meet and the plan limits on (docs/contracts/phase-2.md, "Server details (step 25, tabs)"), with the helpers the Links tab tests share.</summary>
public abstract class LinkTabTestBase(PostgresDatabase database, KeycloakRealm keycloak) : HistoryBoundaryTestBase(database, keycloak)
{
    protected static string LinkBlocks(params string[] urls) =>
        "[{\"type\":\"paragraph\",\"children\":[" + string.Join(",", urls.Select(url => $"{{\"type\":\"text\",\"text\":\"see\",\"marks\":[{{\"type\":\"link\",\"href\":\"{url}\"}}]}}")) + "]}]";

    protected Task<HttpResponseMessage> LinksAsync(Guid organizationId, Guid conversationId, string? username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/links{query}", username);

    protected async Task<JsonNode> LinkPageAsync(Guid organizationId, Guid conversationId, string username, string query = "")
    {
        using var response = await LinksAsync(organizationId, conversationId, username, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
        return await ReadJsonAsync(response);
    }

    protected static string[] Urls(JsonNode page) => [.. page["items"]!.AsArray().Select(item => item!["url"]!.GetValue<string>())];

    protected async Task<Guid> SendLinksAsync(Guid organizationId, Guid conversationId, string username, params string[] urls)
    {
        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages", username, new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(LinkBlocks(urls)) });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }

    protected Task<HttpResponseMessage> EditLinksAsync(Guid organizationId, Guid messageId, string username, params string[] urls) =>
        SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{messageId}", username, new { blocks = JsonNode.Parse(LinkBlocks(urls)) });

    /// <summary>Moves the message, and its link rows, back in time: how a message becomes older than the plan's window.</summary>
    protected async Task AgeWithLinksAsync(Guid messageId, TimeSpan age)
    {
        await AgeAsync(messageId, age);
        await ExecuteAsync("UPDATE messaging.message_links SET created_at = now() - $2 WHERE message_id = $1", messageId, age);
    }

    /// <summary>Gives the messages, and their link rows, the same creation time.</summary>
    protected async Task SetSameTimeAsync(DateTimeOffset at, params Guid[] messageIds)
    {
        await ExecuteAsync("UPDATE messaging.messages SET created_at = $2 WHERE id = ANY($1)", messageIds, at);
        await ExecuteAsync("UPDATE messaging.message_links SET created_at = $2 WHERE message_id = ANY($1)", messageIds, at);
    }
}
