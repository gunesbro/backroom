using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Privacy rules of sync (docs/contracts/phase-2.md, "Privacy" and "Server details (step 14)"; CLAUDE.md, "Privacy rules"): feed rows outlive
/// membership, so every row is checked against the reader's current access before it is returned; the compact state and the snapshot list only
/// the person's own open memberships; Owner and Admin roles give nothing; another organization's rows never appear.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class SyncPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    [Fact]
    public async Task Delta_ARowForAConversationThePersonWasRemovedFrom_IsSkippedButTheRemovedRowAndTheCursorStayAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        await SendBlocksAsync(organizationId, privateId, Alice, MentionBlocks("for you", bob));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        await PumpAsync<ConversationMemberRemoved, MemberRemovedFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bob)).Select(row => row.Kind).Should().Equal(ActivityKinds.Mention, ActivityKinds.Removed);
        var page = await OkAsync(SyncAsync(organizationId, Bob));
        page["activity"]!.AsArray().Select(row => row!["kind"]!.GetValue<string>()).Should().Equal([ActivityKinds.Removed], "the mention names a conversation the person can no longer read");
        FeedSeqs(page).Should().Equal(2);
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf(2), "a skipped row still advances the cursor");
        ConversationIds(page).Should().BeEmpty("the person is no longer a member");
    }

    [Fact]
    public async Task Delta_ARemovedRowOfAPersonWhoIsBackInTheConversation_IsSkippedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        await PumpAsync<ConversationMemberRemoved, MemberRemovedFeedHandler>(organizationId);
        using (var added = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{privateId}/members", Alice, new { accountIds = new[] { bob } }))
        {
            added.EnsureSuccessStatusCode();
        }

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        page["activity"]!.AsArray().Should().BeEmpty("the removal row is stale: the person is an open member again");
        ConversationIds(page).Should().Equal(privateId);
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf(1));
    }

    [Fact]
    public async Task Delta_ThreadReplyAndThreadMentionRows_AreNotReturnedAfterThePersonLeftTheParentPrivateChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        var root = (await SendMessageAsync(organizationId, privateId, Alice, "root"))["id"]!.GetValue<Guid>();
        await ReplyInThreadAsync(organizationId, privateId, root, Bob, MentionBlocks("mine"));
        await ReplyInThreadAsync(organizationId, privateId, root, Alice, MentionBlocks("plain follow-up"));
        await ReplyInThreadAsync(organizationId, privateId, root, Alice, MentionBlocks("look", bob));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        Kinds(await FeedAsync(organizationId, bob)).Should().Contain(ActivityKinds.ThreadReply).And.Contain(ActivityKinds.Mention);
        (await OkAsync(SyncAsync(organizationId, Bob)))["activity"]!.AsArray().Should().NotBeEmpty("while the person is a member the rows are returned");
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        page["activity"]!.AsArray().Should().BeEmpty("the thread is read through its parent, which the person left");
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf((await FeedAsync(organizationId, bob))[^1].Seq));
    }

    [Fact]
    public async Task Delta_ADirectMessageRow_IsNotReturnedAfterThePersonLeftTheGroupDirectMessageAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob, carol } });
        opened.EnsureSuccessStatusCode();
        var group = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        await SendMessageAsync(organizationId, group, Alice, "hello group");
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.DirectMessage);
        (await OkAsync(SyncAsync(organizationId, Bob)))["activity"]!.AsArray().Should().ContainSingle();
        using (var left = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { }))
        {
            left.EnsureSuccessStatusCode();
        }

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        page["activity"]!.AsArray().Should().BeEmpty("a person who left a group direct message reads nothing of it");
        ConversationIds(page).Should().BeEmpty();
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf(1));
    }

    [Fact]
    public async Task Sync_ADeactivatedOrRemovedOrganizationMember_GetsNothingOnBothRoutesAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, bob, 2);
        foreach (var status in new[] { "deactivated", "removed" })
        {
            await ExecuteAsync("UPDATE organization.members SET status = $3 WHERE org_id = $1 AND account_id = $2", organizationId, bob, status);

            using var delta = await SyncAsync(organizationId, Bob);
            using var snapshot = await SnapshotAsync(organizationId, Bob);

            delta.StatusCode.Should().Be(HttpStatusCode.NotFound, status);
            snapshot.StatusCode.Should().Be(HttpStatusCode.NotFound, status);
            (await delta.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("invitation_accepted");
        }
    }

    [Fact]
    public async Task Sync_AnAdminOutsideAPrivateChannelAndADirectMessage_GetsNoRowAndNoStateAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", carol);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        opened.EnsureSuccessStatusCode();
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var secret = await SendMessageAsync(organizationId, privateId, Alice, "SECRETMARKER");
        var dmMessage = await SendMessageAsync(organizationId, dm, Alice, "SECRETMARKER");
        // Rows the writer would never have written for him (stale or forged data): the read filter alone must hold.
        await SeedFeedAsync(organizationId, bob, 1, privateId, "mention", secret["id"]!.GetValue<Guid>());
        await SeedFeedAsync(organizationId, bob, 1, dm, "dm_message", dmMessage["id"]!.GetValue<Guid>());
        await SeedFeedAsync(organizationId, bob, 1, privateId, "added");
        await ExecuteAsync(
            "INSERT INTO messaging.message_mentions (org_id, message_id, conversation_id, account_id) VALUES ($1, $2, $3, $4), ($1, $5, $6, $4)",
            organizationId, secret["id"]!.GetValue<Guid>(), privateId, bob, dmMessage["id"]!.GetValue<Guid>(), dm);

        using var deltaResponse = await SyncAsync(organizationId, Bob);
        using var snapshotResponse = await SnapshotAsync(organizationId, Bob);
        var delta = await ReadJsonAsync(deltaResponse);
        var snapshot = await ReadJsonAsync(snapshotResponse);

        delta["activity"]!.AsArray().Should().BeEmpty();
        delta["conversations"]!.AsArray().Should().BeEmpty();
        delta["cursor"]!.GetValue<string>().Should().Be(CursorOf(3));
        snapshot["conversations"]!.AsArray().Should().BeEmpty();
        snapshot["followedThreads"]!.AsArray().Should().BeEmpty();
        snapshot["openMentions"]!.AsArray().Should().BeEmpty();
        (await deltaResponse.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(privateId.ToString()).And.NotContain(dm.ToString());
    }

    [Fact]
    public async Task Snapshot_ListsOnlyTheConversationsThePersonIsAMemberOfAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var mine = await CreatePrivateChannelAsync(organizationId, Alice, "mine", bob);
        await CreatePrivateChannelAsync(organizationId, Alice, "theirs", carol);
        await CreateChannelAsync(organizationId, Alice, "public but not joined");
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { carol } });
        opened.EnsureSuccessStatusCode();

        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob));
        var delta = await OkAsync(SyncAsync(organizationId, Bob));

        ConversationIds(snapshot).Should().Equal(mine);
        ConversationIds(delta).Should().Equal(mine);
    }

    [Fact]
    public async Task Snapshot_OpenMentions_AreLeftOutOfAConversationThePersonCanNoLongerReadAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        var publicId = await CreateChannelAsync(organizationId, Alice, "open");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{publicId}/join", Bob, new { }))
        {
        }

        await SendBlocksAsync(organizationId, privateId, Alice, MentionBlocks("secret", bob));
        var visible = await SendBlocksAsync(organizationId, publicId, Alice, MentionBlocks("public", bob));
        (await OkAsync(SnapshotAsync(organizationId, Bob)))["openMentions"]!.AsArray().Should().HaveCount(2);
        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice))
        {
        }

        var open = (await OkAsync(SnapshotAsync(organizationId, Bob)))["openMentions"]!.AsArray();

        open.Select(node => node!["messageId"]!.GetValue<Guid>()).Should().Equal([visible["id"]!.GetValue<Guid>()], "the private conversation's mention is gone with the membership");
    }

    [Fact]
    public async Task Sync_AnotherOrganizationsRows_NeverAppearAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var second = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var elsewhereChannel = await CreateChannelAsync(second, Alice, "elsewhere");
        await SeedFeedAsync(second, alice, 2, elsewhereChannel);
        await SeedFeedAsync(first, alice, 1);

        var inFirst = await OkAsync(SyncAsync(first, Alice));
        var inSecond = await OkAsync(SyncAsync(second, Alice));
        var snapshotFirst = await OkAsync(SnapshotAsync(first, Alice));

        FeedSeqs(inFirst).Should().Equal(1);
        inFirst["activity"]![0]!["kind"]!.GetValue<string>().Should().Be("invitation_accepted");
        ConversationIds(inFirst).Should().NotContain(elsewhereChannel);
        FeedSeqs(inSecond).Should().Equal(1, 2);
        ConversationIds(snapshotFirst).Should().NotContain(elsewhereChannel);
        snapshotFirst["cursor"]!.GetValue<string>().Should().Be(CursorOf(1), "the cursor row of the other organization is not this one's");
        using var ahead = await SyncAsync(first, Alice, $"?since={CursorOf(2)}");
        ahead.StatusCode.Should().Be(HttpStatusCode.Conflict, "the other organization's numbers do not count here");
    }
}
