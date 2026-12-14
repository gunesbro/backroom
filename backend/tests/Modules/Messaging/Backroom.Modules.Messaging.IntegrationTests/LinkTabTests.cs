using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The Links tab (docs/contracts/phase-2.md, flow 6 step 7 and "Server details (step 25, tabs)"): order, paging, what edits and deletes do, and the plan's boundary.</summary>
[Collection(CellCollection.Name)]
public sealed class LinkTabTests(PostgresDatabase database, KeycloakRealm keycloak) : LinkTabTestBase(database, keycloak)
{
    [Fact]
    public async Task List_ReturnsTheLinksNewestMessageFirstWithTheShapeTheClientNeedsAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var first = await SendLinksAsync(organizationId, channelId, Alice, "https://one.example.test/a");
        var second = await SendLinksAsync(organizationId, channelId, Bob, "https://two.example.test/b", "http://Three.example.test/c", "https://two.example.test/b");
        await SendMessageAsync(organizationId, channelId, Alice, "no links here");

        var page = await LinkPageAsync(organizationId, channelId, Bob);

        Urls(page).Should().Equal("https://two.example.test/b", "http://Three.example.test/c", "https://one.example.test/a");
        page["next"].Should().BeNull();
        var items = page["items"]!.AsArray();
        items[0]!.AsObject().Select(pair => pair.Key).Should().BeEquivalentTo("messageId", "url", "host", "sharedBy", "createdAt");
        items[0]!["messageId"]!.GetValue<Guid>().Should().Be(second);
        items[0]!["host"]!.GetValue<string>().Should().Be("two.example.test");
        items[0]!["sharedBy"]!.GetValue<Guid>().Should().Be(bob);
        items[1]!["host"]!.GetValue<string>().Should().Be("three.example.test");
        items[2]!["messageId"]!.GetValue<Guid>().Should().Be(first);
        items[2]!["sharedBy"]!.GetValue<Guid>().Should().Be(alice);
        items[0]!["createdAt"]!.GetValue<DateTimeOffset>().Should().BeAfter(items[2]!["createdAt"]!.GetValue<DateTimeOffset>());
    }

    [Fact]
    public async Task List_WhenMessagesShareTheirCreationTime_PagesWithoutGapsOrDuplicatesAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var ids = new List<Guid>();
        var expected = new List<string>();
        for (var message = 0; message < 6; message++)
        {
            var urls = Enumerable.Range(0, 1 + (message % 3)).Select(link => $"https://m{message}.example.test/{link}").ToArray();
            ids.Add(await SendLinksAsync(organizationId, channelId, Alice, urls));
        }

        // Three groups of two messages with one creation time each: the order inside a group comes from the message id, then the position.
        var now = DateTimeOffset.UtcNow;
        await SetSameTimeAsync(now.AddMinutes(-1), ids[0], ids[1]);
        await SetSameTimeAsync(now.AddMinutes(-2), ids[2], ids[3]);
        await SetSameTimeAsync(now.AddMinutes(-3), ids[4], ids[5]);

        var all = Urls(await LinkPageAsync(organizationId, channelId, Alice, "?limit=100"));
        all.Should().HaveCount(1 + 2 + 3 + 1 + 2 + 3).And.OnlyHaveUniqueItems();

        foreach (var size in new[] { 1, 2, 3, 4 })
        {
            expected.Clear();
            string? cursor = null;
            var pages = 0;
            do
            {
                var page = await LinkPageAsync(organizationId, channelId, Alice, $"?limit={size}" + (cursor is null ? string.Empty : $"&before={cursor}"));
                expected.AddRange(Urls(page));
                cursor = page["next"]?.GetValue<string>();
                page["items"]!.AsArray().Count.Should().BeLessThanOrEqualTo(size);
                pages++;
            }
            while (cursor is not null && pages < 50);

            expected.Should().Equal(all, $"pages of {size} give the same sequence without gaps or repeats");
        }
    }

    [Fact]
    public async Task List_WhenAMessageHasManyLinks_ACursorMayFallInsideItAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var many = await SendLinksAsync(organizationId, channelId, Alice, "https://a.example.test/1", "https://a.example.test/2", "https://a.example.test/3");

        var first = await LinkPageAsync(organizationId, channelId, Alice, "?limit=2");
        var second = await LinkPageAsync(organizationId, channelId, Alice, $"?limit=2&before={first["next"]!.GetValue<string>()}");

        Urls(first).Should().Equal("https://a.example.test/1", "https://a.example.test/2");
        Urls(second).Should().Equal("https://a.example.test/3");
        second["next"].Should().BeNull();
        second["items"]![0]!["messageId"]!.GetValue<Guid>().Should().Be(many);
    }

    [Fact]
    public async Task List_AfterAnEditThatRemovedTheLink_NoLongerListsItAndKeepsTheMessagePlaceAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var edited = await SendLinksAsync(organizationId, channelId, Alice, "https://old.example.test/secret-path");
        await SendLinksAsync(organizationId, channelId, Alice, "https://newer.example.test/");

        using (var edit = await EditLinksAsync(organizationId, edited, Alice, "https://kept.example.test/"))
        {
            edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync(CancellationToken));
        }

        var afterReplace = await LinkPageAsync(organizationId, channelId, Bob);
        Urls(afterReplace).Should().Equal("https://newer.example.test/", "https://kept.example.test/");
        afterReplace.ToJsonString().Should().NotContain("old.example.test", "an edit replaces the message's link rows; the old address is gone");

        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{edited}", Alice, new { blocks = JsonNode.Parse(Paragraph("no link any more")) }))
        {
            edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync(CancellationToken));
        }

        Urls(await LinkPageAsync(organizationId, channelId, Bob)).Should().Equal("https://newer.example.test/");
    }

    [Fact]
    public async Task List_AfterADelete_NoLongerListsTheMessagesLinksAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var doomed = await SendLinksAsync(organizationId, channelId, Alice, "https://gone.example.test/");
        await SendLinksAsync(organizationId, channelId, Alice, "https://stays.example.test/");

        using (var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{doomed}", Alice, null))
        {
            delete.StatusCode.Should().Be(HttpStatusCode.NoContent, await delete.Content.ReadAsStringAsync(CancellationToken));
        }

        Urls(await LinkPageAsync(organizationId, channelId, Bob)).Should().Equal("https://stays.example.test/");
    }

    [Fact]
    public async Task List_WhenThePlanHidesOlderMessages_LeavesTheirLinksOutAndKeepsThePageFullAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var ids = new List<Guid>();
        for (var message = 0; message < 6; message++)
        {
            ids.Add(await SendLinksAsync(organizationId, channelId, Alice, $"https://h{message}.example.test/"));
        }

        await AgeWithLinksAsync(ids[0], TimeSpan.FromDays(30));
        await AgeWithLinksAsync(ids[1], TimeSpan.FromDays(31));
        Limits.Set(organizationId, Days);

        var all = await LinkPageAsync(organizationId, channelId, Bob);
        var firstPage = await LinkPageAsync(organizationId, channelId, Bob, "?limit=2");
        var secondPage = await LinkPageAsync(organizationId, channelId, Bob, $"?limit=2&before={firstPage["next"]!.GetValue<string>()}");

        Urls(all).Should().Equal("https://h5.example.test/", "https://h4.example.test/", "https://h3.example.test/", "https://h2.example.test/");
        Urls(firstPage).Should().Equal("https://h5.example.test/", "https://h4.example.test/");
        Urls(secondPage).Should().Equal("https://h3.example.test/", "https://h2.example.test/");
        firstPage["next"].Should().NotBeNull();
        LinkCursor.TryDecode(firstPage["next"]!.GetValue<string>(), out _, out var named, out var position).Should().BeTrue();
        (named, position).Should().Be((ids[4], 1), "the cursor names the last link shown, never a hidden message");
        secondPage["next"].Should().BeNull("the two older messages are hidden by the plan: not listed, and no empty page for them");
        all.ToJsonString().Should().NotContain("h0.example.test").And.NotContain("h1.example.test");
    }

    [Fact]
    public async Task List_ForAThread_ShowsTheLinksOfItsRepliesNotTheChannelsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = await SendLinksAsync(organizationId, channelId, Alice, "https://root.example.test/");
        using var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{root}/replies", Bob,
            new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(LinkBlocks("https://reply.example.test/")) });
        reply.StatusCode.Should().Be(HttpStatusCode.Created, await reply.Content.ReadAsStringAsync(CancellationToken));
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();

        Urls(await LinkPageAsync(organizationId, channelId, Alice)).Should().Equal("https://root.example.test/");
        Urls(await LinkPageAsync(organizationId, threadId, Alice)).Should().Equal("https://reply.example.test/");
    }

    [Fact]
    public async Task List_AfterAForward_ShowsTheOriginalsLinkOnlyWhereItWasSentAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var target = await CreateChannelAsync(organizationId, Alice, "Elsewhere");
        var original = await SendLinksAsync(organizationId, channelId, Alice, "https://forwarded.example.test/");
        using var forward = await PostAsync(
            $"/api/v1/orgs/{organizationId}/messages/{original}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() });
        forward.StatusCode.Should().Be(HttpStatusCode.Created, await forward.Content.ReadAsStringAsync(CancellationToken));

        Urls(await LinkPageAsync(organizationId, channelId, Alice)).Should().Equal("https://forwarded.example.test/");
        Urls(await LinkPageAsync(organizationId, target, Alice)).Should().BeEmpty("a copy carries no content of its own, so it adds no link row");
    }

    [Fact]
    public async Task List_AfterAForwardWithANote_ShowsTheNotesLinkInTheTargetsTabAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var target = await CreateChannelAsync(organizationId, Alice, "Elsewhere");
        var original = await SendLinksAsync(organizationId, channelId, Alice, "https://original.example.test/");
        using var forward = await PostAsync(
            $"/api/v1/orgs/{organizationId}/messages/{original}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, note = JsonNode.Parse(LinkBlocks("https://note.example.test/")), clientRequestId = Guid.NewGuid() });
        forward.StatusCode.Should().Be(HttpStatusCode.Created, await forward.Content.ReadAsStringAsync(CancellationToken));

        Urls(await LinkPageAsync(organizationId, target, Alice)).Should().Equal("https://note.example.test/");
        Urls(await LinkPageAsync(organizationId, channelId, Alice)).Should().Equal("https://original.example.test/");
    }

    [Fact]
    public async Task List_WithAnInvalidPageSizeOrCursor_AnswersBadRequestAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await SendLinksAsync(organizationId, channelId, Alice, "https://a.example.test/");

        foreach (var (query, code) in new[]
        {
            ("?limit=0", "messaging.page_invalid"),
            ("?limit=101", "messaging.page_invalid"),
            ("?limit=-1", "messaging.page_invalid"),
            ("?before=not-a-cursor", "messaging.cursor_invalid"),
            ("?before=", "messaging.cursor_invalid"),
            ("?before=AAAA", "messaging.cursor_invalid"),
            ("?before=" + new string('A', 200), "messaging.cursor_invalid"),
        })
        {
            using var response = await LinksAsync(organizationId, channelId, Alice, query);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, query);
            (await ErrorCodeAsync(response)).Should().Be(code, query);
        }

        // A cursor of another list (the conversation list's) is not a links cursor.
        using var foreign = await LinksAsync(organizationId, channelId, Alice, "?before=" + Backroom.Modules.Messaging.Application.Conversations.ConversationCursor.Encode(DateTimeOffset.UtcNow, Guid.NewGuid()));
        foreign.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task List_WithALimit_UsesTheDefaultOfFiftyAndTheMaximumOfAHundredAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, $2, n, n, $3, gen_random_uuid(), 'seeded', '[]'::jsonb, now() - make_interval(secs => 1000 - n) FROM generate_series(1, 120) AS n
            """,
            organizationId, channelId, await AccountAsync(Alice));
        await ExecuteAsync(
            """
            INSERT INTO messaging.message_links (org_id, conversation_id, message_id, position, url, host, created_at)
            SELECT org_id, conversation_id, id, 1, 'https://bulk.example.test/' || seq, 'bulk.example.test', created_at FROM messaging.messages WHERE conversation_id = $1 AND text = 'seeded'
            """,
            channelId);

        (await LinkPageAsync(organizationId, channelId, Alice))["items"]!.AsArray().Should().HaveCount(50);
        var max = await LinkPageAsync(organizationId, channelId, Alice, "?limit=100");
        max["items"]!.AsArray().Should().HaveCount(100);
        max["next"].Should().NotBeNull();
    }
}
