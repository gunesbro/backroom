using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The scheduled-message API (docs/contracts/phase-2.md, "Server details (step 18)"): create, list, get, edit, delete and its checks.</summary>
[Collection(CellCollection.Name)]
public sealed class ScheduledMessageTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    [Fact]
    public async Task Create_WithTextInTheRange_AnswersTheDraftAndListsItAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();

        var created = await ScheduledAsync(organizationId, Alice, channelId, "Later", TimeSpan.FromHours(2));

        created["status"]!.GetValue<string>().Should().Be("pending");
        created["text"]!.GetValue<string>().Should().Be("Later");
        created["blocks"].Should().BeNull();
        created["conversationId"]!.GetValue<Guid>().Should().Be(channelId);
        created["sendAt"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(Time.GetUtcNow().AddHours(2), TimeSpan.FromSeconds(1));
        (await ListedIdsAsync(organizationId, Alice)).Should().Equal(created["id"]!.GetValue<string>());
        using var get = await GetAsync($"/api/v1/orgs/{organizationId}/scheduled-messages/{created["id"]!.GetValue<Guid>()}", Alice);
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        (await QuerySingleAsync("SELECT account_id FROM messaging.scheduled_messages WHERE id = $1", created["id"]!.GetValue<Guid>()))[0].Should().Be(alice);
        // Nothing was sent yet.
        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
    }

    [Fact]
    public async Task CreateAndEdit_WithAttachments_AreRefusedWithTheirOwnCodeAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var created = await ScheduledAsync(organizationId, Alice, channelId, "Later", TimeSpan.FromHours(2));

        using var create = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "x", sendAt = At(TimeSpan.FromHours(1)), attachments = new[] { Guid.NewGuid() } });
        using var edit = await PatchScheduledAsync(organizationId, created["id"]!.GetValue<Guid>(), Alice, new { text = "y", attachments = new[] { Guid.NewGuid() } });

        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(create)).Should().Be("messaging.scheduled_attachments_unsupported");
        edit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(edit)).Should().Be("messaging.scheduled_attachments_unsupported");
        (await ListedIdsAsync(organizationId, Alice)).Should().Equal(created["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_WithBlocks_StoresTheCanonicalBlocksAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var blocks = JsonNode.Parse("[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"Rich\",\"marks\":[{\"type\":\"bold\"}]}]}]");

        using var response = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, blocks, sendAt = At(TimeSpan.FromHours(1)) });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await ReadJsonAsync(response);
        created["text"].Should().BeNull();
        created["blocks"]![0]!["children"]![0]!["text"]!.GetValue<string>().Should().Be("Rich");
    }

    [Theory]
    [InlineData(30)]
    [InlineData(121 * 24 * 3600)]
    public async Task Create_OutsideTheRange_IsRefusedAsync(int seconds)
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        using var response = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "x", sendAt = At(TimeSpan.FromSeconds(seconds)) });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.scheduled_invalid");
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("send_at.range");
    }

    [Fact]
    public async Task Create_AtTheEdgesOfTheRange_IsAcceptedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        await ScheduledAsync(organizationId, Alice, channelId, "soon", TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        await ScheduledAsync(organizationId, Alice, channelId, "far", TimeSpan.FromDays(120) - TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("send_at", "tomorrow")]
    [InlineData("send_at", "2030-01-01T10:00:00")]
    [InlineData("send_at", null)]
    public async Task Create_WithAnUnreadableTime_IsRefusedAsync(string reason, string? sendAt)
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        using var response = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "x", sendAt });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be(reason);
    }

    [Fact]
    public async Task Create_WithAZoneOffset_StoresTheInstantAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var instant = Time.GetUtcNow().AddHours(3);
        var local = instant.ToOffset(TimeSpan.FromHours(3)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

        using var response = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "x", sendAt = local });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(response))["sendAt"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(instant, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Create_WithAnEmptyText_IsRefusedAsync(string text)
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        using var response = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text, sendAt = At(TimeSpan.FromHours(1)) });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.message_invalid");
    }

    [Fact]
    public async Task Create_InAConversationTheCallerCannotUse_AnswersAtOnceAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret");
        var archivedId = await CreateChannelAsync(organizationId, Alice, "old");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{archivedId}/archive", Alice, new { }))
        {
        }

        // Not a reader of a private channel: the same answer as an unknown conversation.
        using var hidden = await ScheduleAsync(organizationId, Bob, new { conversationId = privateId, text = "x", sendAt = At(TimeSpan.FromHours(1)) });
        using var unknown = await ScheduleAsync(organizationId, Bob, new { conversationId = Guid.NewGuid(), text = "x", sendAt = At(TimeSpan.FromHours(1)) });
        using var archived = await ScheduleAsync(organizationId, Alice, new { conversationId = archivedId, text = "x", sendAt = At(TimeSpan.FromHours(1)) });
        // A reader of a public channel who has not joined is no member.
        var third = await CreateChannelAsync(organizationId, Alice, "open");
        using var notMember = await ScheduleAsync(organizationId, Bob, new { conversationId = third, text = "x", sendAt = At(TimeSpan.FromHours(1)) });

        hidden.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(hidden)).Should().Be(await ErrorCodeAsync(unknown));
        archived.StatusCode.Should().Be(HttpStatusCode.Conflict);
        notMember.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ListedIdsAsync(organizationId, Alice)).Should().BeEmpty();
        _ = channelId;
    }

    [Fact]
    public async Task Create_AsAThreadReply_NeedsALiveRootOfTheConversationAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "other");
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        var foreignRoot = (await SendMessageAsync(organizationId, other, Alice, "elsewhere"))["id"]!.GetValue<Guid>();

        using var good = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, threadRootMessageId = root, alsoSendToChannel = true, text = "reply", sendAt = At(TimeSpan.FromHours(1)) });
        using var wrong = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, threadRootMessageId = foreignRoot, text = "reply", sendAt = At(TimeSpan.FromHours(1)) });
        using var both = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, threadRootMessageId = root, replyToMessageId = root, text = "reply", sendAt = At(TimeSpan.FromHours(1)) });
        using var orphan = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, alsoSendToChannel = true, text = "reply", sendAt = At(TimeSpan.FromHours(1)) });

        good.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(good))["alsoSendToChannel"]!.GetValue<bool>().Should().BeTrue();
        wrong.StatusCode.Should().Be(HttpStatusCode.NotFound);
        both.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        orphan.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Create_WithAQuote_NeedsAMessageOfTheSameConversationAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "other");
        var quoted = (await SendMessageAsync(organizationId, channelId, Bob, "quote me"))["id"]!.GetValue<Guid>();
        var foreign = (await SendMessageAsync(organizationId, other, Alice, "elsewhere"))["id"]!.GetValue<Guid>();

        using var good = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, replyToMessageId = quoted, text = "re", sendAt = At(TimeSpan.FromHours(1)) });
        using var bad = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, replyToMessageId = foreign, text = "re", sendAt = At(TimeSpan.FromHours(1)) });

        good.StatusCode.Should().Be(HttpStatusCode.Created);
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(bad)).Should().Be("messaging.reply_invalid");
    }

    [Fact]
    public async Task Create_AtThe101stPendingMessage_IsRefusedAndOtherPeopleAreNotAffectedAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            SELECT $1, gen_random_uuid(), $2, $3, 'filler', now() + interval '10 days', 'pending', now(), now() FROM generate_series(1, 99)
            """,
            organizationId, alice, channelId);

        using var hundredth = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "100th", sendAt = At(TimeSpan.FromHours(1)) });
        using var over = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "101st", sendAt = At(TimeSpan.FromHours(1)) });
        using var bobs = await ScheduleAsync(organizationId, Bob, new { conversationId = channelId, text = "mine", sendAt = At(TimeSpan.FromHours(1)) });

        hundredth.StatusCode.Should().Be(HttpStatusCode.Created);
        over.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(over)).Should().Be("messaging.scheduled_limit");
        bobs.StatusCode.Should().Be(HttpStatusCode.Created);
        _ = bob;
    }

    [Fact]
    public async Task Create_ConcurrentlyAtTheLimit_NeverPassesItAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            SELECT $1, gen_random_uuid(), $2, $3, 'filler', now() + interval '10 days', 'pending', now(), now() FROM generate_series(1, 95)
            """,
            organizationId, alice, channelId);

        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(async n =>
        {
            using var response = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "n" + n, sendAt = At(TimeSpan.FromHours(1)) });
            return response.StatusCode;
        }));

        answers.Count(code => code == HttpStatusCode.Created).Should().Be(5);
        answers.Count(code => code == HttpStatusCode.Conflict).Should().Be(7);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.scheduled_messages WHERE account_id = $1", alice))[0].Should().Be(100L);
    }

    [Fact]
    public async Task List_PagesBySendTime_AndRejectsABadCursorAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var third = await ScheduledAsync(organizationId, Alice, channelId, "c", TimeSpan.FromHours(3));
        var first = await ScheduledAsync(organizationId, Alice, channelId, "a", TimeSpan.FromHours(1));
        var second = await ScheduledAsync(organizationId, Alice, channelId, "b", TimeSpan.FromHours(2));

        using var pageOne = await ListScheduledAsync(organizationId, Alice, "?limit=2");
        var one = await ReadJsonAsync(pageOne);
        using var pageTwo = await ListScheduledAsync(organizationId, Alice, "?limit=2&after=" + one["next"]!.GetValue<string>());
        var two = await ReadJsonAsync(pageTwo);

        one["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).Should().Equal(first["id"]!.GetValue<string>(), second["id"]!.GetValue<string>());
        two["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>()).Should().Equal(third["id"]!.GetValue<string>());
        two["next"].Should().BeNull();
        using var bad = await ListScheduledAsync(organizationId, Alice, "?after=garbage");
        using var tooMany = await ListScheduledAsync(organizationId, Alice, "?limit=101");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        tooMany.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Update_ChangesTheBodyAndTheTimeAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var created = await ScheduledAsync(organizationId, Alice, channelId, "first", TimeSpan.FromHours(1));
        var id = created["id"]!.GetValue<Guid>();

        using var response = await PatchScheduledAsync(organizationId, id, Alice, new { text = "second", sendAt = At(TimeSpan.FromHours(5)) });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await ReadJsonAsync(response);
        updated["text"]!.GetValue<string>().Should().Be("second");
        updated["sendAt"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(Time.GetUtcNow().AddHours(5), TimeSpan.FromSeconds(1));
        using var empty = await PatchScheduledAsync(organizationId, id, Alice, new { });
        using var badTime = await PatchScheduledAsync(organizationId, id, Alice, new { sendAt = At(TimeSpan.FromSeconds(5)) });
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        badTime.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Delete_RemovesTheDraftAndItsContentAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "Erase-Me-Marker", TimeSpan.FromHours(1)))["id"]!.GetValue<Guid>();

        using var response = await DeleteScheduledAsync(organizationId, id, Alice);
        using var again = await DeleteScheduledAsync(organizationId, id, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        again.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CountRowsAsync(id)).Should().Be(0);
        await DispatchAsync();
        Time.Advance(TimeSpan.FromHours(2));
        (await DispatchAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Changes_AnnounceScheduledChangedToTheAuthorsOwnAccountOnlyAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var before = Publisher.ScheduledChanges.Count;

        var id = (await ScheduledAsync(organizationId, Alice, channelId, "x", TimeSpan.FromHours(1)))["id"]!.GetValue<Guid>();
        using (await PatchScheduledAsync(organizationId, id, Alice, new { text = "y" }))
        {
        }

        using (await DeleteScheduledAsync(organizationId, id, Alice))
        {
        }

        var events = Publisher.ScheduledChanges.Skip(before).ToList();
        events.Should().HaveCount(3);
        events.Should().OnlyContain(change => change.OrgId == organizationId && change.AccountId == alice && change.ScheduledId == id);
    }

    [Fact]
    public async Task Create_WithAnEmptyThreadRootId_IsRefusedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        using var unknownRoot = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, threadRootMessageId = Guid.Empty, text = "x", sendAt = At(TimeSpan.FromHours(1)) });

        unknownRoot.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
