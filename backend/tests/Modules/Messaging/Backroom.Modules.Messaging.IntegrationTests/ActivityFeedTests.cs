using AwesomeAssertions;
using System.Net;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Realtime.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Phase 2 step 13 (docs/contracts/phase-2.md, flow 3 and "Server details (step 13)"; docs/adr/0011): what the feed writer writes for
/// each event, by whom, and the precedence between the kinds.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ActivityFeedTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    private const string Marker = "SECRETMARKER";

    [Fact]
    public async Task Mention_InAChannelMessage_GivesTheMentionedPersonARowAndNobodyElseAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var sent = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks(Marker, bob, alice));

        (await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId)).Should().Be(1);

        var rows = await FeedAsync(organizationId, bob);
        rows.Should().ContainSingle();
        rows[0].Kind.Should().Be(ActivityKinds.Mention);
        rows[0].Seq.Should().Be(1);
        rows[0].ConversationId.Should().Be(channelId);
        rows[0].MessageId.Should().Be(sent["id"]!.GetValue<Guid>());
        rows[0].ActorAccountId.Should().Be(alice);
        (await FeedAsync(organizationId, alice)).Should().BeEmpty("the author never gets a row for their own message, even when they mention themselves");
        var announced = (await ActivityEventsAsync(organizationId)).Should().ContainSingle().Subject;
        announced["kind"]!.GetValue<string>().Should().Be(ActivityKinds.Mention);
        announced["account_ids"]!.AsArray().Select(node => node!.GetValue<Guid>()).Should().Equal(bob);
        announced.ToJsonString().Should().NotContain(Marker, "the event carries ids only");
        var live = Publisher.Activity.Should().ContainSingle().Subject;
        (live.AccountId, live.FeedSeq, live.Kind, live.MessageId).Should().Be((bob, 1L, ActivityKinds.Mention, sent["id"]!.GetValue<Guid>()));
        live.Epoch.Should().Be(TestCellEpoch.Initial.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task QuotedReply_WithoutAMention_GivesTheQuotedAuthorAQuotedReplyRowAndNoDirectEventAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var original = (await SendMessageAsync(organizationId, channelId, Bob, "question"))["id"]!.GetValue<Guid>();
        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "answer", replyToMessageId = original });
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        (await ActivityEventsAsync(organizationId)).Should().BeEmpty("with the feed on, the send path writes no direct quoted-reply event");
        (await PendingCountAsync(organizationId)).Should().Be(1, "the quote will produce a row");
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.QuotedReply);
        var announced = (await ActivityEventsAsync(organizationId)).Should().ContainSingle().Subject;
        announced["kind"]!.GetValue<string>().Should().Be(ActivityKinds.QuotedReply);
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Precedence_AMentionWinsOverAQuotedReply_OneRowAndOneNotificationAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var original = (await SendMessageAsync(organizationId, channelId, Bob, "question"))["id"]!.GetValue<Guid>();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("you", bob), replyTo: original);

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.Mention);
        var announced = (await ActivityEventsAsync(organizationId)).Should().ContainSingle("a person is notified once per message").Subject;
        announced["kind"]!.GetValue<string>().Should().Be(ActivityKinds.Mention);
    }

    [Fact]
    public async Task ThreadReply_GivesFollowersARowButNotTheAuthorOrAnyoneWhoUnfollowedAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        var first = await ReplyInThreadAsync(organizationId, channelId, root, Bob, MentionBlocks("first"));
        var threadId = first["threadId"]!.GetValue<Guid>();
        await ReplyInThreadAsync(organizationId, channelId, root, Alice, MentionBlocks("second"));

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        // Alice (the root's author) follows from the first reply, Bob (the replier) too: each is told of the other's reply, not of their own.
        Kinds(await FeedAsync(organizationId, alice)).Should().Equal(ActivityKinds.ThreadReply);
        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.ThreadReply);
        (await FeedAsync(organizationId, alice))[0].MessageId.Should().Be(first["message"]!["id"]!.GetValue<Guid>());

        using (await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Bob))
        {
        }

        await ReplyInThreadAsync(organizationId, channelId, root, Alice, MentionBlocks("third"));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        (await FeedAsync(organizationId, bob)).Should().HaveCount(1, "Bob stopped following, so the third reply is not in his feed");
    }

    [Fact]
    public async Task DirectMessage_GivesTheOtherMembersARowAndNotTheSenderAsync()
    {
        var (organizationId, _, alice, bob) = await ChannelWithBobAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var dm = await OpenAsync(organizationId, Alice, bob);
        var group = await OpenAsync(organizationId, Alice, bob, carol);
        await SendMessageAsync(organizationId, dm, Alice, "hi");
        await SendMessageAsync(organizationId, group, Bob, "hello all");

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.DirectMessage);
        Kinds(await FeedAsync(organizationId, alice)).Should().Equal(ActivityKinds.DirectMessage);
        Kinds(await FeedAsync(organizationId, carol)).Should().Equal(ActivityKinds.DirectMessage);
        (await FeedAsync(organizationId, bob))[0].ConversationId.Should().Be(dm);
        (await FeedAsync(organizationId, alice))[0].ConversationId.Should().Be(group);
    }

    [Fact]
    public async Task OrdinaryChannelMessage_WritesNothingAndNoPendingMarkAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendMessageAsync(organizationId, channelId, Alice, "hello channel");

        (await PendingCountAsync(organizationId)).Should().Be(0, "nothing will be written, so there is nothing to wait for");
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bob)).Should().BeEmpty("ordinary channel messages never go into the feed");
        (await ActivityEventsAsync(organizationId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Edit_ThatAddsAMention_GivesTheNewPersonARowOnceAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var sent = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("no one"));
        using var edit = await RequestAsync(
            HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{sent["id"]!.GetValue<Guid>()}", Alice,
            new { blocks = System.Text.Json.Nodes.JsonNode.Parse(MentionBlocks("now", bob)) });
        edit.StatusCode.Should().Be(HttpStatusCode.OK);
        (await PendingCountAsync(organizationId)).Should().Be(1, "the edit added a mention");

        await PumpAsync<MessageEdited, MessageEditedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.Mention);
        (await PendingCountAsync(organizationId)).Should().Be(0);
        using var again = await RequestAsync(
            HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{sent["id"]!.GetValue<Guid>()}", Alice,
            new { blocks = System.Text.Json.Nodes.JsonNode.Parse(MentionBlocks("still", bob)) });
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        await PumpAsync<MessageEdited, MessageEditedFeedHandler>(organizationId);
        (await FeedAsync(organizationId, bob)).Should().HaveCount(1, "a person mentioned before is not told again");
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task MemberAdded_GivesTheAddedPersonARowButNotWhoJoinedThemselvesOrACreatorOrA1To1DmAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret");
        using var add = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{privateId}/members", Alice, new { accountIds = new[] { bob } });
        add.EnsureSuccessStatusCode();
        await OpenAsync(organizationId, Alice, bob);
        (await PendingCountAsync(organizationId)).Should().Be(1, "only the addition by someone else will produce a row");

        await PumpAsync<ConversationMemberAdded, MemberAddedFeedHandler>(organizationId);

        var rows = await FeedAsync(organizationId, bob);
        rows.Should().ContainSingle();
        (rows[0].Kind, rows[0].ConversationId, rows[0].ActorAccountId).Should().Be((ActivityKinds.Added, privateId, alice));
        (await FeedAsync(organizationId, alice)).Should().BeEmpty("they created the channel and opened the DM themselves");
        (await ActivityEventsAsync(organizationId)).Should().ContainSingle().Which["kind"]!.GetValue<string>().Should().Be(ActivityKinds.Added);
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task MemberRemoved_GivesTheRemovedPersonARowAndNotWhoLeftAndAnnouncesNothingAsync()
    {
        var (organizationId, _, alice, bob) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        var carol = await AddSilentMemberAsync(organizationId);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{privateId}/members", Alice, new { accountIds = new[] { carol } }))
        {
        }

        using var remove = await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bob}", Alice);
        remove.EnsureSuccessStatusCode();
        using var leave = await RequestAsync(HttpMethod.Post, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/leave", Alice);
        leave.EnsureSuccessStatusCode();

        await PumpAsync<ConversationMemberAdded, MemberAddedFeedHandler>(organizationId);
        await PumpAsync<ConversationMemberRemoved, MemberRemovedFeedHandler>(organizationId);

        var rows = await FeedAsync(organizationId, bob);
        // The earlier addition wrote nothing: by the time the writer ran, Bob could no longer read the channel.
        Kinds(rows).Should().Equal(ActivityKinds.Removed);
        (rows[0].ConversationId, rows[0].MessageId, rows[0].ActorAccountId).Should().Be((privateId, null, alice));
        (await FeedAsync(organizationId, alice)).Should().BeEmpty("leaving is one's own act");
        (await ActivityEventsAsync(organizationId)).Should().OnlyContain(announced => announced["kind"]!.GetValue<string>() == ActivityKinds.Added, "a removal notifies nobody");
        Publisher.Activity.Should().Contain(live => live.AccountId == bob && live.Kind == ActivityKinds.Removed, "the removed person's other devices learn of it live");
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Redelivery_OfAnEvent_WritesNothingTwiceAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hi", bob));

        (await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId)).Should().Be(1);
        (await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId)).Should().Be(0, "the inbox skips an event it has seen");

        (await FeedAsync(organizationId, bob)).Should().ContainSingle();
        (await ActivityEventsAsync(organizationId)).Should().ContainSingle();
        Publisher.Activity.Should().ContainSingle();
    }

    [Fact]
    public async Task Seq_UnderConcurrentWriters_IsGaplessAndUniquePerAccountAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        const int Messages = 24;
        for (var i = 0; i < Messages; i++)
        {
            await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("m" + i, bob));
        }

        var events = (await OutboxPayloadsAsync(organizationId, MessagePosted.EventType))
            .Select(payload => Backroom.BuildingBlocks.Infrastructure.Messaging.IntegrationEventSerializer.Deserialize<MessagePosted>(payload)!)
            .ToList();
        await Task.WhenAll(events.Select(posted => DeliverAsync<MessagePosted, MessagePostedFeedHandler>(posted)));

        var rows = await FeedAsync(organizationId, bob);
        rows.Select(row => row.Seq).Should().Equal(Enumerable.Range(1, Messages).Select(n => (long)n), "one number per row, in order, none skipped");
        rows.Select(row => row.MessageId).Distinct().Should().HaveCount(Messages);
        (await QuerySingleAsync("SELECT last_seq FROM messaging.activity_cursors WHERE org_id = $1 AND account_id = $2", organizationId, bob))[0].Should().Be((long)Messages);
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Rows_HoldIdsOnly_NeverTheMessageContentAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks(Marker, bob));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        var dump = await QuerySingleAsync(
            "SELECT string_agg(a::text, ' ') FROM messaging.activity a UNION ALL SELECT string_agg(p::text, ' ') FROM messaging.feed_pending p UNION ALL SELECT string_agg(c::text, ' ') FROM messaging.activity_cursors c");
        (dump[0]?.ToString() ?? string.Empty).Should().NotContain(Marker);
        Logs.Entries.Should().NotContain(entry => entry.Contains(Marker, StringComparison.Ordinal));
    }

    private Task<Guid> OpenAsync(Guid organizationId, string username, params Guid[] others) => OpenDirectAsync(organizationId, username, others);

    private async Task<Guid> OpenDirectAsync(Guid organizationId, string username, Guid[] others)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", username, new { accountIds = others });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }
}
