using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>Features:Threads</c> off (the default): replying, the followed threads list and follow and unfollow answer
/// <c>404 messaging.threads_unavailable</c> and store nothing; reads carry no thread fields.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ThreadFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    [Fact]
    public async Task ThreadRoutes_WithTheFlagOff_AreUnavailableAndStoreNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var rootId = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();

        using var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{rootId}/replies", Alice, new { clientMessageId = Guid.NewGuid(), text = "x" });
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/threads", Alice);
        using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{Guid.CreateVersion7()}/follow", Alice, null);
        using var unfollow = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{Guid.CreateVersion7()}/follow", Alice, null);
        using var history = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);

        foreach (var response in new[] { reply, list, follow, unfollow })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.threads_unavailable");
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE kind = 'thread' AND org_id = $1", organizationId)).Should().Equal(0L);
        var root = (await ReadJsonAsync(history))["items"]![0]!;
        root["thread"].Should().BeNull("no thread, so no following either");
        root["broadcastOf"].Should().BeNull();
    }

    [Fact]
    public async Task Reads_OfARootWhoseThreadIsStored_WithTheFlagOff_CarryNoThreadAndNoFollowingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var rootId = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        var alice = await AccountAsync(Alice);
        var threadId = Guid.CreateVersion7();
        await ExecuteAsync("INSERT INTO messaging.conversations (id, org_id, kind, parent_conversation_id, root_message_id, created_by, created_at) VALUES ($1, $2, 'thread', $3, $4, $5, now())", threadId, organizationId, channelId, rootId, alice);
        await ExecuteAsync("UPDATE messaging.messages SET thread_id = $2, reply_count = 1, last_reply_at = now() WHERE id = $1", rootId, threadId);
        await ExecuteAsync("INSERT INTO messaging.thread_followers (org_id, account_id, thread_id, unfollowed, updated_at) VALUES ($1, $2, $3, false, now())", organizationId, alice, threadId);

        using var history = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);

        var body = await history.Content.ReadAsStringAsync(CancellationToken);
        body.Should().NotContain("following").And.NotContain("\"thread\"");
    }
}
