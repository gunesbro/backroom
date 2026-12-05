using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>lastMessageAt</c> and <c>preview</c> of the conversation list items, and <c>kind=direct</c> (docs/contracts/phase-2.md, "Server details (step 17)").
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SidebarPreviewTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    protected override bool ForwardingEnabled => true;

    private async Task ForwardWithoutNoteAsync(Guid organizationId, Guid messageId, string username, Guid target)
    {
        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/messages/{messageId}/forward", username,
            new { targets = new[] { new { conversationId = target } }, note = (object?)null, clientRequestId = Guid.NewGuid() });
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(CancellationToken));
    }

    // Live copies of an original that carry no text (a forward without a note), put on top of the conversation's newest message.
    private async Task AddNoteLessForwardsAsync(Guid organizationId, Guid conversationId, Guid author, Guid original, int count)
    {
        await ExecuteAsync(
            """
            WITH base AS (SELECT max(seq) AS top FROM messaging.messages WHERE conversation_id = $2),
            added AS (
                INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, forward_of_message_id)
                SELECT gen_random_uuid(), $1, $2, base.top + n, base.top + n, $3, gen_random_uuid(), now(), $4
                FROM base CROSS JOIN generate_series(1, $5) AS n
                RETURNING seq)
            UPDATE messaging.conversations SET change_seq = change_seq + $5, last_message_seq = last_message_seq + $5, last_message_at = now()
            WHERE id = $2
            """,
            organizationId, conversationId, author, original, count);
    }

    private async Task<JsonNode> ItemAsync(Guid organizationId, string username, Guid conversationId, string query = "")
    {
        using var response = await ListAsync(organizationId, username, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadJsonAsync(response))["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == conversationId)!;
    }

    private async Task DeleteMessageAsync(Guid organizationId, Guid messageId, string username)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", username, null);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task List_WithTheFlagOn_CarriesTheNewestMessageAsPreviewAndItsTimeAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendMessageAsync(organizationId, channelId, Alice, "older");
        var newest = (await SendMessageAsync(organizationId, channelId, Bob, "the newest"))["id"]!.GetValue<Guid>();

        foreach (var query in new[] { string.Empty, "?filter=unread", "?kind=public_channel" })
        {
            var item = await ItemAsync(organizationId, Alice, channelId, query);
            item["preview"]!.AsObject().Select(property => property.Key).Should().BeEquivalentTo(["messageId", "authorAccountId", "text"]);
            item["preview"]!["authorAccountId"]!.GetValue<Guid>().Should().Be(bob);
            item["preview"]!["messageId"]!.GetValue<Guid>().Should().Be(newest);
            item["preview"]!["text"]!.GetValue<string>().Should().Be("the newest");
            item["lastMessageAt"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5));
        }
    }

    [Fact]
    public async Task List_OfAConversationWithoutMessages_CarriesNeitherFieldAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        var item = await ItemAsync(organizationId, Alice, channelId);

        item["preview"].Should().BeNull();
        item["lastMessageAt"].Should().BeNull();
    }

    [Fact]
    public async Task List_OfArchivedConversations_CarriesThePreviewAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await SendMessageAsync(organizationId, channelId, Bob, "before the archive");
        await ExecuteAsync("UPDATE messaging.conversations SET archived_at = now() WHERE id = $1", channelId);

        var item = await ItemAsync(organizationId, Alice, channelId, "?archived=true");

        item["preview"]!["text"]!.GetValue<string>().Should().Be("before the archive");
        item["lastMessageAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task List_WhenTheNewestMessageIsDeleted_PreviewsThePreviousOneAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await SendMessageAsync(organizationId, channelId, Alice, "keeps");
        var newest = (await SendMessageAsync(organizationId, channelId, Bob, "goes"))["id"]!.GetValue<Guid>();

        await DeleteMessageAsync(organizationId, newest, Bob);

        var item = await ItemAsync(organizationId, Alice, channelId);
        item["preview"]!["text"]!.GetValue<string>().Should().Be("keeps");
        item["preview"]!["messageId"]!.GetValue<Guid>().Should().NotBe(newest);
    }

    [Fact]
    public async Task List_WhenEveryMessageIsDeleted_HasNoPreviewButKeepsTheTimeAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var only = (await SendMessageAsync(organizationId, channelId, Bob, "gone soon"))["id"]!.GetValue<Guid>();

        await DeleteMessageAsync(organizationId, only, Bob);

        var item = await ItemAsync(organizationId, Alice, channelId);
        item["preview"].Should().BeNull();
        item["lastMessageAt"].Should().NotBeNull("the list still orders by the time of the newest send");
        item.ToJsonString().Should().NotContain("gone soon");
    }

    [Fact]
    public async Task List_WithLongText_CutsThePreviewTo120CharactersAtATextElementBoundaryAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        await SendMessageAsync(organizationId, channelId, Alice, new string('a', 300));
        await SendMessageAsync(organizationId, other, Alice, new string('b', 119) + "\U0001F44D" + "tail");

        (await ItemAsync(organizationId, Alice, channelId))["preview"]!["text"]!.GetValue<string>().Should().Be(new string('a', 120));
        (await ItemAsync(organizationId, Alice, other))["preview"]!["text"]!.GetValue<string>().Should().Be(new string('b', 119), "a surrogate pair is never cut");
    }

    [Fact]
    public async Task List_OfARichTextMessage_PreviewsItsDerivedPlainTextAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var id = (await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hello", bob)))["id"]!.GetValue<Guid>();
        var derived = (string)(await QuerySingleAsync("SELECT text FROM messaging.messages WHERE id = $1", id))[0]!;

        var item = await ItemAsync(organizationId, Alice, channelId);

        item["preview"]!["text"]!.GetValue<string>().Should().Be(derived).And.StartWith("hello");
    }

    [Fact]
    public async Task List_WhenTheNewestMessageIsAForwardWithoutANote_PreviewsTheOneBeforeItAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        await SendMessageAsync(organizationId, channelId, Alice, "earlier text");
        var original = (await SendMessageAsync(organizationId, other, Alice, "forwarded original"))["id"]!.GetValue<Guid>();

        await ForwardWithoutNoteAsync(organizationId, original, Alice, channelId);

        (await ItemAsync(organizationId, Alice, channelId))["preview"]!["text"]!.GetValue<string>().Should().Be("earlier text");
    }

    [Fact]
    public async Task List_WhenTheNewest50LiveMessagesHaveNoText_HasNoPreviewButATextInsideTheWindowIsFoundAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        var original = (await SendMessageAsync(organizationId, other, Alice, "forwarded original"))["id"]!.GetValue<Guid>();
        await SendMessageAsync(organizationId, channelId, Alice, "the only text");
        await AddNoteLessForwardsAsync(organizationId, channelId, alice, original, 49);

        (await ItemAsync(organizationId, Alice, channelId))["preview"]!["text"]!.GetValue<string>().Should().Be("the only text", "it is the 50th live message");

        await AddNoteLessForwardsAsync(organizationId, channelId, alice, original, 11);

        var item = await ItemAsync(organizationId, Alice, channelId);
        item["preview"].Should().BeNull("the text is now the 61st live message, outside the look-back");
        item["lastMessageAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task List_WhenTheBroadcastsReplyIsDeleted_PreviewsThePreviousMessageAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "the root"))["id"]!.GetValue<Guid>();
        Guid reply;
        using (var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{root}/replies", Bob,
            new { clientMessageId = Guid.NewGuid(), text = "reply to everyone", alsoSendToChannel = true }))
        {
            response.EnsureSuccessStatusCode();
            reply = (await ReadJsonAsync(response))["message"]!["id"]!.GetValue<Guid>();
        }

        (await ItemAsync(organizationId, Alice, channelId))["preview"]!["text"]!.GetValue<string>().Should().Be("reply to everyone");

        await DeleteMessageAsync(organizationId, reply, Bob);

        var item = await ItemAsync(organizationId, Alice, channelId);
        item["preview"]!["text"]!.GetValue<string>().Should().Be("the root");
        item.ToJsonString().Should().NotContain("reply to everyone");
    }

    [Fact]
    public async Task List_WithACombiningOrJoinedSequenceAtTheCut_NeverSplitsItAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        const string Family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        await SendMessageAsync(organizationId, channelId, Alice, new string('d', 119) + "x\u0301" + "tail");
        await SendMessageAsync(organizationId, other, Alice, new string('f', 113) + Family + "tail");

        (await ItemAsync(organizationId, Alice, channelId))["preview"]!["text"]!.GetValue<string>().Should().Be(new string('d', 119), "x plus its accent (no precomposed form, so NFC keeps it) is one element");
        (await ItemAsync(organizationId, Alice, other))["preview"]!["text"]!.GetValue<string>().Should().Be(new string('f', 113), "a joined emoji is one element");
    }

    [Fact]
    public async Task List_WhenTheNewestMessageIsAThreadBroadcast_PreviewsTheRepliesTextAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        using (var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{root}/replies", Bob,
            new { clientMessageId = Guid.NewGuid(), text = "reply to everyone", alsoSendToChannel = true }))
        {
            reply.EnsureSuccessStatusCode();
        }

        var item = await ItemAsync(organizationId, Alice, channelId);

        item["preview"]!["text"]!.GetValue<string>().Should().Be("reply to everyone");
        item["preview"]!["authorAccountId"]!.GetValue<Guid>().Should().Be(bob, "a broadcast row shows its reply's author");
        var rowId = (await QuerySingleAsync("SELECT id FROM messaging.messages WHERE kind = 'thread_broadcast' AND conversation_id = $1", channelId))[0];
        item["preview"]!["messageId"]!.GetValue<Guid>().Should().Be((Guid)rowId!, "the preview names the channel's own row");
    }

    [Fact]
    public async Task List_OfAThread_IsNotListedAndAReplyWithoutBroadcastDoesNotChangeTheChannelPreviewAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        using (var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{root}/replies", Bob,
            new { clientMessageId = Guid.NewGuid(), text = "quiet reply", alsoSendToChannel = false }))
        {
            reply.EnsureSuccessStatusCode();
        }

        (await ItemAsync(organizationId, Alice, channelId))["preview"]!["text"]!.GetValue<string>().Should().Be("root");
    }

    [Fact]
    public async Task List_PreviewsEveryRowOfAPageFromItsOwnConversationAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var expected = new Dictionary<Guid, string>();
        for (var index = 0; index < 5; index++)
        {
            var channel = await CreateChannelAsync(organizationId, Alice, $"Room{index}");
            await SendMessageAsync(organizationId, channel, Alice, $"first {index}");
            await SendMessageAsync(organizationId, channel, Alice, $"last {index}");
            expected[channel] = $"last {index}";
        }

        using var response = await ListAsync(organizationId, Alice, "?limit=3");
        var page = await ReadJsonAsync(response);

        page["items"]!.AsArray().Should().HaveCount(3);
        foreach (var item in page["items"]!.AsArray())
        {
            item!["preview"]!["text"]!.GetValue<string>().Should().Be(expected[item["id"]!.GetValue<Guid>()]);
        }
    }

    [Fact]
    public async Task List_KindDirect_ListsDmsAndGroupDmsOnlyAndCombinesWithFilterAndSearchAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        var dave = await AddNamedMemberAsync(organizationId, "Dave");
        var channel = await CreateChannelAsync(organizationId, Alice, "General");
        var pair = await OpenDmAsync(organizationId, Alice, carol);
        var group = await OpenDmAsync(organizationId, Alice, carol, dave);
        var solo = await OpenDmAsync(organizationId, Alice, dave);

        (await ListIdsAsync(organizationId, Alice, "?kind=direct")).Should().BeEquivalentTo([pair, group, solo]).And.NotContain(channel);
        (await ListIdsAsync(organizationId, Alice, "?kind=direct&filter=groups")).Should().Equal(group);
        (await ListIdsAsync(organizationId, Alice, "?kind=direct&filter=people")).Should().BeEquivalentTo([pair, solo]);
        (await ListIdsAsync(organizationId, Alice, "?kind=direct&q=carol")).Should().BeEquivalentTo([pair, group]);
        (await ListIdsAsync(organizationId, Alice, "?kind=direct&filter=people&q=dave")).Should().Equal(solo);
        (await ListIdsAsync(organizationId, Alice, "?kind=direct&filter=starred")).Should().BeEmpty();
    }

    [Fact]
    public async Task List_KindDirect_PagesByTheKeysetAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var created = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            created.Add(await OpenDmAsync(organizationId, Alice, await AddNamedMemberAsync(organizationId, $"Person{index}")));
        }

        using var first = await ListAsync(organizationId, Alice, "?kind=direct&limit=2");
        var page = await ReadJsonAsync(first);
        using var second = await ListAsync(organizationId, Alice, $"?kind=direct&limit=2&after={page["next"]!.GetValue<string>()}");
        var rest = await ReadJsonAsync(second);

        var seen = page["items"]!.AsArray().Concat(rest["items"]!.AsArray()).Select(item => item!["id"]!.GetValue<Guid>());
        seen.Should().BeEquivalentTo(created).And.OnlyHaveUniqueItems();
        rest["next"].Should().BeNull();
    }
}
