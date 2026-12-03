using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>Features:ActivityFeed</c> off (the default): nothing is marked pending, the feed tables stay empty, and a quoted reply notifies its
/// author directly in the send transaction exactly as before step 13.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ActivityFeedFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    protected override bool ActivityFeedEnabled => false;

    [Fact]
    public async Task Changes_WithTheFeedOff_WriteNoPendingMarkAndKeepTheDirectQuotedReplyEventAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var original = (await SendMessageAsync(organizationId, channelId, Bob, "question"))["id"]!.GetValue<Guid>();
        using var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "answer", replyToMessageId = original });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        var sent = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hey", bob));
        using var edit = await RequestAsync(
            HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{sent["id"]!.GetValue<Guid>()}", Alice,
            new { blocks = System.Text.Json.Nodes.JsonNode.Parse(MentionBlocks("hey", bob, alice)) });
        edit.EnsureSuccessStatusCode();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        (await PendingCountAsync(organizationId)).Should().Be(0);
        var direct = (await ActivityEventsAsync(organizationId)).Should().ContainSingle().Subject;
        direct["kind"]!.GetValue<string>().Should().Be(ActivityKinds.QuotedReply);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.activity WHERE org_id = $1", organizationId))[0].Should().Be(0L);
    }

    [Fact]
    public async Task Writer_WhenTheWorkerHasTheFlagOnAndTheAppDoesNot_WritesNoRowAndNoSecondQuotedReplyAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var original = (await SendMessageAsync(organizationId, channelId, Bob, "question"))["id"]!.GetValue<Guid>();
        using var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "answer", replyToMessageId = original });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);

        // The worker side of the cell runs the writer (the test cell registers it whatever the flag says).
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        (await QuerySingleAsync("SELECT count(*) FROM messaging.activity WHERE org_id = $1", organizationId))[0].Should().Be(0L);
        (await ActivityEventsAsync(organizationId)).Should().ContainSingle("only the send's own quoted reply event exists");
    }
}
