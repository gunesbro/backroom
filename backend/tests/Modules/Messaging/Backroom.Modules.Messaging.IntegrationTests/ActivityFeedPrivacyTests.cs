using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Privacy rules of the activity feed (docs/contracts/phase-2.md, "Privacy"; CLAUDE.md, "Privacy rules"): a person who cannot read a
/// conversation gets no row about it, whatever their role, and a row never carries content. The check is made when the row is written,
/// not when the message was sent.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class ActivityFeedPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    [Fact]
    public async Task PrivateChannel_APersonRemovedBeforeTheWriterRuns_GetsNoMentionRowAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        await SendBlocksAsync(organizationId, privateId, Alice, MentionBlocks("for you", bob));
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bob)).Should().BeEmpty("they can no longer read the conversation, so nothing about its messages reaches their feed");
        (await ActivityEventsAsync(organizationId)).Should().BeEmpty();
        Publisher.Activity.Should().BeEmpty();
    }

    [Fact]
    public async Task PrivateChannel_OwnerAndAdminOutsideAndAFormerFollower_GetNoThreadReplyRowAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", carol);
        var root = (await SendMessageAsync(organizationId, privateId, Alice, "root"))["id"]!.GetValue<Guid>();
        var first = await ReplyInThreadAsync(organizationId, privateId, root, Alice, MentionBlocks("reply"));
        var threadId = first["threadId"]!.GetValue<Guid>();
        // Stale follower rows of people who never were, or no longer are, members (rows stay when someone leaves, ADR 0011).
        await ExecuteAsync(
            "INSERT INTO messaging.thread_followers (org_id, account_id, thread_id, unfollowed, updated_at) VALUES ($1, $2, $3, false, now()), ($1, $4, $3, false, now())",
            organizationId, bob, threadId, Guid.CreateVersion7());
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{carol}", Alice))
        {
        }

        await ReplyInThreadAsync(organizationId, privateId, root, Alice, MentionBlocks("another reply"));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bob)).Should().BeEmpty("an Admin outside a private channel reads nothing of it");
        (await FeedAsync(organizationId, carol)).Should().BeEmpty("a follower who left the channel reads nothing of it");
        (await FeedAsync(organizationId, alice)).Should().BeEmpty("the author");
        (await ActivityEventsAsync(organizationId)).Should().BeEmpty();
    }

    [Fact]
    public async Task DirectMessage_AnOrganizationAdminWhoIsNotAMember_GetsNoRowAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        opened.EnsureSuccessStatusCode();
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        await SendMessageAsync(organizationId, dm, Alice, "between us");

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, carol)).Should().Equal(ActivityKinds.DirectMessage);
        (await FeedAsync(organizationId, bob)).Should().BeEmpty();
        (await ActivityEventsAsync(organizationId)).Should().ContainSingle().Which["account_ids"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task Edit_AddingAMentionOfSomeoneWhoLeft_GetsNoRowAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        var sent = await SendBlocksAsync(organizationId, privateId, Alice, MentionBlocks("plain"));
        using var edit = await RequestAsync(
            HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{sent["id"]!.GetValue<Guid>()}", Alice,
            new { blocks = System.Text.Json.Nodes.JsonNode.Parse(MentionBlocks("now", bob)) });
        edit.EnsureSuccessStatusCode();
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        await PumpAsync<ConversationMemberAdded, MemberAddedFeedHandler>(organizationId);
        await PumpAsync<ConversationMemberRemoved, MemberRemovedFeedHandler>(organizationId);
        await PumpAsync<MessageEdited, MessageEditedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.Removed);
        (await PendingCountAsync(organizationId)).Should().Be(0, "the writer is done with the event even though it wrote nothing");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "Constant statements of this test.")]
    public async Task Rows_InAnotherOrganization_AreNotVisibleThroughTheApplicationRoleAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hi", bob));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        await using var connection = new Npgsql.NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        string[] counts =
        [
            "SELECT count(*) FROM messaging.activity",
            "SELECT count(*) FROM messaging.activity_cursors",
            "SELECT count(*) FROM messaging.feed_pending",
            "SELECT count(*) FROM messaging.mention_settings",
        ];
        foreach (var sql in counts)
        {
            await using var command = new Npgsql.NpgsqlCommand(sql, connection);
            ((long)(await command.ExecuteScalarAsync(CancellationToken))!).Should().Be(0, $"row-level security hides every organization's rows without an entered organization: {sql}");
        }
    }
}
