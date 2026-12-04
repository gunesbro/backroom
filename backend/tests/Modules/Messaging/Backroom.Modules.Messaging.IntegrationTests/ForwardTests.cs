using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Forwarding (docs/contracts/phase-2.md, "Server details (step 16)"): the request, its limits, idempotency and what a copy is.</summary>
[Collection(CellCollection.Name)]
public sealed class ForwardTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    [Fact]
    public async Task Forward_ToTwoChannels_StoresOneCopyEachWithTheNoteAndNoContentOfTheOriginalAsync()
    {
        var (organizationId, general, other, alice, bob) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "the original text"))["id"]!.GetValue<Guid>();

        using var response = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }, new { conversationId = general }], NoteBlocks("see this"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var copies = (await ReadJsonAsync(response))["copies"]!.AsArray();
        copies.Select(copy => copy!["conversationId"]!.GetValue<Guid>()).Should().Equal(other, general);
        copies.Should().OnlyContain(copy => copy!["seq"]!.GetValue<long>() > 0 && copy["epoch"]!.GetValue<string>().Length > 0);
        var stored = await QuerySingleAsync(
            "SELECT count(*), count(*) FILTER (WHERE text = 'see this' AND blocks IS NULL AND forward_note_blocks IS NOT NULL AND author_account_id = $2 AND forward_of_message_id = $3) FROM messaging.messages WHERE org_id = $1 AND forward_of_message_id IS NOT NULL",
            organizationId, bob, original);
        stored.Should().Equal(2L, 2L);
        var copyInOther = await MessageAsync(organizationId, other, copies[0]!["messageId"]!.GetValue<Guid>(), Alice);
        copyInOther["blocks"]!.AsArray().Should().BeEmpty();
        copyInOther["text"]!.GetValue<string>().Should().Be("see this");
        copyInOther["noteBlocks"]![0]!["children"]![0]!["text"]!.GetValue<string>().Should().Be("see this");
        copyInOther["forward"]!["text"]!.GetValue<string>().Should().Be("the original text");
        copyInOther["forward"]!["authorAccountId"]!.GetValue<Guid>().Should().Be(alice);
        copyInOther["authorAccountId"]!.GetValue<Guid>().Should().Be(bob);
        var live = Publisher.Messages.Where(message => message.Message.Forward is not null).ToList();
        live.Should().HaveCount(2);
        live.Select(message => message.ConversationId).Should().BeEquivalentTo([other, general]);
        live.Should().OnlyContain(message => message.Message.Blocks.Count == 0 && message.Message.Text == "see this" && message.Message.Forward!.Source.Name == "General");
    }

    [Fact]
    public async Task Forward_WithoutANote_ShowsAnEmptyTextAndNoNoteBlocksAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "plain"))["id"]!.GetValue<Guid>();

        var copies = await ForwardToAsync(organizationId, original, Bob, other);

        var copy = await MessageAsync(organizationId, other, copies[other], Bob);
        copy["text"]!.GetValue<string>().Should().BeEmpty();
        copy["noteBlocks"].Should().BeNull();
        copy["forward"]!["text"]!.GetValue<string>().Should().Be("plain");
    }

    [Fact]
    public async Task Forward_Retried_ReturnsTheSameCopiesAndStoresNoNewOnesAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "once"))["id"]!.GetValue<Guid>();
        var requestId = Guid.NewGuid();
        object[] targets = [new { conversationId = other }, new { conversationId = general }];

        using var first = await ForwardAsync(organizationId, original, Bob, targets, requestId: requestId);
        using var retry = await ForwardAsync(organizationId, original, Bob, targets, requestId: requestId);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(retry)).ToJsonString().Should().Be((await ReadJsonAsync(first)).ToJsonString());
        (await CopyCountAsync(organizationId)).Should().Be(2);
    }

    [Fact]
    public async Task Forward_WithTheSameRequestIdForAnotherOriginal_StoresNewCopiesAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var one = (await SendMessageAsync(organizationId, general, Alice, "one"))["id"]!.GetValue<Guid>();
        var two = (await SendMessageAsync(organizationId, general, Alice, "two"))["id"]!.GetValue<Guid>();
        var requestId = Guid.NewGuid();

        using var first = await ForwardAsync(organizationId, one, Bob, [new { conversationId = other }], requestId: requestId);
        using var second = await ForwardAsync(organizationId, two, Bob, [new { conversationId = other }], requestId: requestId);

        (first.StatusCode, second.StatusCode).Should().Be((HttpStatusCode.Created, HttpStatusCode.Created));
        (await CopyCountAsync(organizationId)).Should().Be(2);
    }

    [Fact]
    public async Task Forward_WithDuplicateTargets_MergesThemAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "dup"))["id"]!.GetValue<Guid>();

        using var response = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }, new { conversationId = other }, new { conversationId = other }]);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(response))["copies"]!.AsArray().Should().ContainSingle();
        (await CopyCountAsync(organizationId)).Should().Be(1);
    }

    [Fact]
    public async Task Forward_ToElevenDistinctTargets_IsInvalidAndToTenWithDuplicatesIsAcceptedAsync()
    {
        var (organizationId, general, _, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "wide"))["id"]!.GetValue<Guid>();
        var channels = new List<Guid>();
        for (var index = 0; index < 11; index++)
        {
            channels.Add(await CreateChannelAsync(organizationId, Alice, $"Channel {index}"));
        }

        using var eleven = await ForwardAsync(organizationId, original, Alice, [.. channels.Select(id => (object)new { conversationId = id })]);
        using var tenWithDuplicates = await ForwardAsync(organizationId, original, Alice, [.. channels.Take(10).Concat(channels.Take(5)).Select(id => (object)new { conversationId = id })]);

        eleven.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(eleven)).Should().Be("messaging.forward_invalid");
        (await ReadJsonAsync(eleven))["reason"]!.GetValue<string>().Should().Be("targets");
        tenWithDuplicates.StatusCode.Should().Be(HttpStatusCode.Created, "duplicates are removed before the limit is applied");
        (await CopyCountAsync(organizationId)).Should().Be(10);
    }

    [Fact]
    public async Task Forward_WithAMalformedBody_IsInvalidWithTheReasonAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        var path = $"/api/v1/orgs/{organizationId}/messages/{original}/forward";

        var cases = new (object Body, string Reason)[]
        {
            (new { targets = Array.Empty<object>(), clientRequestId = Guid.NewGuid() }, "targets"),
            (new { clientRequestId = Guid.NewGuid() }, "targets"),
            (new { targets = new object[] { new { conversationId = other, accountIds = new[] { Guid.NewGuid() } } }, clientRequestId = Guid.NewGuid() }, "target_form"),
            (new { targets = new object[] { new { } }, clientRequestId = Guid.NewGuid() }, "target_form"),
            (new { targets = new object[] { new { accountIds = Array.Empty<Guid>() } }, clientRequestId = Guid.NewGuid() }, "target_form"),
            (new { targets = new object[] { new { conversationId = other } } }, "client_request_id"),
            (new { targets = new object[] { new { conversationId = other } }, clientRequestId = Guid.Empty }, "client_request_id"),
        };
        foreach (var (body, reason) in cases)
        {
            using var response = await PostAsync(path, Bob, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, reason);
            (await ErrorCodeAsync(response)).Should().Be("messaging.forward_invalid");
            (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be(reason);
        }

        (await CopyCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Forward_WithATooLongOrEmptyNote_IsAMessageInvalidAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();

        using var tooLong = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks(new string('n', 1001)));
        using var empty = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks("   "));
        using var maximum = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks(new string('n', 1000)));

        (tooLong.StatusCode, await ErrorCodeAsync(tooLong)).Should().Be((HttpStatusCode.BadRequest, "messaging.message_invalid"));
        (await ReadJsonAsync(tooLong))["reason"]!.GetValue<string>().Should().Be("note.length");
        (empty.StatusCode, await ErrorCodeAsync(empty)).Should().Be((HttpStatusCode.BadRequest, "messaging.message_invalid"));
        maximum.StatusCode.Should().Be(HttpStatusCode.Created);
        (await CopyCountAsync(organizationId)).Should().Be(1);
    }

    [Fact]
    public async Task Forward_OfAPoll_IsInvalidWithTheReasonKindAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var poll = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at, kind) VALUES ($1, $2, $3, 500, 500, $4, $5, 'poll?', '[]', now(), 'poll')",
            poll, organizationId, general, alice, Guid.NewGuid());

        using var response = await ForwardAsync(organizationId, poll, Bob, [new { conversationId = other }]);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.forward_invalid");
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("kind");
    }

    [Fact]
    public async Task Forward_WhenOriginalHasItsLastCopiesLeft_AnswersTheLimitWithTheRemainingNumberAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "popular"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 98);
        var third = await CreateChannelAsync(organizationId, Alice, "Third");
        var fourth = await CreateChannelAsync(organizationId, Alice, "Fourth");

        using var tooMany = await ForwardAsync(organizationId, original, Alice, [new { conversationId = general }, new { conversationId = third }, new { conversationId = fourth }]);
        using var fits = await ForwardAsync(organizationId, original, Alice, [new { conversationId = third }, new { conversationId = fourth }]);
        using var full = await ForwardAsync(organizationId, original, Alice, [new { conversationId = general }]);

        tooMany.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(tooMany)).Should().Be("messaging.forward_limit");
        (await ReadJsonAsync(tooMany))["remaining"]!.GetValue<int>().Should().Be(2);
        fits.StatusCode.Should().Be(HttpStatusCode.Created);
        full.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadJsonAsync(full))["remaining"]!.GetValue<int>().Should().Be(0);
        (await CopyCountAsync(organizationId)).Should().Be(100, "a refused call stores nothing, not even for the targets that fit");
    }

    [Fact]
    public async Task Forward_Concurrently_NeverExceedsTheCapAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "race"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 97);
        var third = await CreateChannelAsync(organizationId, Alice, "Third");
        var fourth = await CreateChannelAsync(organizationId, Alice, "Fourth");
        var fifth = await CreateChannelAsync(organizationId, Alice, "Fifth");
        var sixth = await CreateChannelAsync(organizationId, Alice, "Sixth");

        var responses = await Task.WhenAll(
            ForwardAsync(organizationId, original, Alice, [new { conversationId = third }, new { conversationId = fourth }]),
            ForwardAsync(organizationId, original, Alice, [new { conversationId = fifth }, new { conversationId = sixth }]),
            ForwardAsync(organizationId, original, Alice, [new { conversationId = general }, new { conversationId = third }]));

        responses.Count(response => response.StatusCode == HttpStatusCode.Created).Should().Be(1, "97 and 2 copies fit, a second pair would make 101");
        responses.Count(response => response.StatusCode == HttpStatusCode.Conflict).Should().Be(2);
        (await CopyCountAsync(organizationId)).Should().Be(99);
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    [Fact]
    public async Task Forward_MoreThanTenTimesAMinute_IsRateLimitedAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "burst"))["id"]!.GetValue<Guid>();

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? limited = null;
        for (var index = 0; index < 11; index++)
        {
            var response = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }]);
            statuses.Add(response.StatusCode);
            if (index < 10)
            {
                response.Dispose();
            }
            else
            {
                limited = response;
            }
        }

        statuses.Take(10).Should().OnlyContain(status => status == HttpStatusCode.Created);
        statuses[10].Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(limited!)).Should().Be("messaging.rate_limited");
        limited!.Headers.RetryAfter.Should().NotBeNull();
        limited.Dispose();
    }

    [Fact]
    public async Task Forward_ToAccountIds_CreatesTheDirectMessageAndReopensItNextTimeAsync()
    {
        var (organizationId, general, _, _, bob) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "for bob"))["id"]!.GetValue<Guid>();

        using var first = await ForwardAsync(organizationId, original, Alice, [new { accountIds = new[] { bob } }]);
        using var second = await ForwardAsync(organizationId, original, Alice, [new { accountIds = new[] { bob } }]);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        var firstCopy = (await ReadJsonAsync(first))["copies"]![0]!;
        var dm = firstCopy["conversationId"]!.GetValue<Guid>();
        (await ReadJsonAsync(second))["copies"]![0]!["conversationId"]!.GetValue<Guid>().Should().Be(dm);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1 AND kind = 'dm'", organizationId)).Should().Equal(1L);
        var copy = await MessageAsync(organizationId, dm, firstCopy["messageId"]!.GetValue<Guid>(), Bob);
        copy["forward"]!["text"]!.GetValue<string>().Should().Be("for bob");
    }

    [Fact]
    public async Task Forward_ToAccountIds_WhenARefusalFollows_LeavesNoDirectMessageBehindAsync()
    {
        var (organizationId, general, other, alice, bob) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 100);

        using var response = await ForwardAsync(organizationId, original, Alice, [new { accountIds = new[] { bob } }]);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1 AND kind = 'dm'", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Forward_WithNoteMentions_WritesTheMentionRowOfTheCopyOnly_AndTheOriginalsMentionsNeverNotifyAgainAsync()
    {
        var (organizationId, general, other, alice, bob) = await TwoChannelsAsync();
        var original = (await SendBlocksAsync(organizationId, general, Alice, MentionBlocks("hello", bob)))["id"]!.GetValue<Guid>();
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        (await FeedAsync(organizationId, bob)).Should().ContainSingle("the original mentioned Bob once").Which.MessageId.Should().Be(original);

        // Forwarded without a note: the copy mentions nobody.
        var plainCopies = await ForwardToAsync(organizationId, original, Alice, other);
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        (await FeedAsync(organizationId, bob)).Select(row => row.MessageId).Should().Equal(original);

        // Forwarded with a note that mentions Bob: a mention row for the copy.
        using var withNote = await ForwardAsync(
            organizationId, original, Alice, [new { conversationId = general }], JsonNode.Parse(MentionBlocks("fyi", bob)));
        withNote.StatusCode.Should().Be(HttpStatusCode.Created);
        var noteCopy = (await ReadJsonAsync(withNote))["copies"]![0]!["messageId"]!.GetValue<Guid>();
        (await PendingCountAsync(organizationId)).Should().BeGreaterThan(0, "the copy with a mention marks itself pending, like a send");
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        var rows = await FeedAsync(organizationId, bob);
        rows.Select(row => (row.Kind, row.MessageId)).Should().Equal((ActivityKinds.Mention, (Guid?)original), (ActivityKinds.Mention, (Guid?)noteCopy));
        rows.Should().NotContain(row => row.MessageId == plainCopies[other]);
        (await FeedAsync(organizationId, alice)).Should().BeEmpty();
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Forward_ToADirectMessage_GivesTheOtherMemberADirectMessageRowAsync()
    {
        var (organizationId, general, _, alice, bob) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Bob, "dm me"))["id"]!.GetValue<Guid>();
        using var dm = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob } });
        var dmId = (await ReadJsonAsync(dm))["id"]!.GetValue<Guid>();

        var copies = await ForwardToAsync(organizationId, original, Alice, dmId);
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        var rows = await FeedAsync(organizationId, bob);
        var row = rows.Should().ContainSingle().Subject;
        (row.Kind, row.MessageId, row.ActorAccountId).Should().Be((ActivityKinds.DirectMessage, (Guid?)copies[dmId], alice));
    }

    [Fact]
    public async Task Forward_OfACopy_PointsAtTheOriginalAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var third = await CreateChannelAsync(organizationId, Alice, "Third");
        var original = (await SendMessageAsync(organizationId, general, Alice, "root content"))["id"]!.GetValue<Guid>();
        var firstCopy = (await ForwardToAsync(organizationId, original, Alice, other))[other];

        var second = await ForwardToAsync(organizationId, firstCopy, Alice, third);

        (await QuerySingleAsync("SELECT forward_of_message_id FROM messaging.messages WHERE id = $1", second[third])).Should().Equal(original);
        var copy = await MessageAsync(organizationId, third, second[third], Alice);
        copy["forward"]!["originalMessageId"]!.GetValue<Guid>().Should().Be(original);
        copy["forward"]!["text"]!.GetValue<string>().Should().Be("root content");
    }

    [Fact]
    public async Task Forward_OfAReplyInAThread_LinksThroughItsRootAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var root = (await SendMessageAsync(organizationId, general, Alice, "root"))["id"]!.GetValue<Guid>();
        var reply = await ReplyInThreadAsync(organizationId, general, root, Bob, "[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"in thread\"}]}]");
        var replyId = reply["message"]!["id"]!.GetValue<Guid>();
        var threadId = reply["threadId"]!.GetValue<Guid>();

        var copies = await ForwardToAsync(organizationId, replyId, Alice, other);

        var forward = (await MessageAsync(organizationId, other, copies[other], Alice))["forward"]!;
        forward["originalMessageId"]!.GetValue<Guid>().Should().Be(replyId);
        forward["originalConversationId"]!.GetValue<Guid>().Should().Be(general);
        forward["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        forward["rootMessageId"]!.GetValue<Guid>().Should().Be(root);
        forward["source"]!["name"]!.GetValue<string>().Should().Be("General");
    }

    [Fact]
    public async Task Edit_OfACopy_IsConflictAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        var copy = (await ForwardToAsync(organizationId, original, Bob, other))[other];

        using var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{copy}", Bob, new { blocks = NoteBlocks("changed") });
        using var byAnother = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{copy}", Alice, new { blocks = NoteBlocks("changed") });

        (edit.StatusCode, await ErrorCodeAsync(edit)).Should().Be((HttpStatusCode.Conflict, "messaging.message_not_editable"));
        (byAnother.StatusCode, await ErrorCodeAsync(byAnother)).Should().Be((HttpStatusCode.Forbidden, "messaging.not_author"));
    }

    [Fact]
    public async Task Delete_OfACopyByItsForwarder_LeavesATombstoneWithoutTheNoteAndTheOriginalAliveAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "keep me"))["id"]!.GetValue<Guid>();
        using var forwarded = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks("private note"));
        var copy = (await ReadJsonAsync(forwarded))["copies"]![0]!["messageId"]!.GetValue<Guid>();

        using var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{copy}", Bob, null);

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        var tombstone = await MessageAsync(organizationId, other, copy, Alice);
        tombstone["deletedAt"].Should().NotBeNull();
        tombstone["forward"].Should().BeNull();
        tombstone["noteBlocks"].Should().BeNull();
        (await QuerySingleAsync("SELECT forward_note_blocks IS NULL AND text IS NULL FROM messaging.messages WHERE id = $1", copy)).Should().Equal(true);
        (await MessageAsync(organizationId, general, original, Alice))["deletedAt"].Should().BeNull();
        using var again = await ForwardAsync(organizationId, copy, Bob, [new { conversationId = general }]);
        (again.StatusCode, await ErrorCodeAsync(again)).Should().Be((HttpStatusCode.NotFound, "messaging.message_not_found"));
    }

    [Fact]
    public async Task Copy_ReactedPinnedAndQuoted_BehavesLikeAnyMessageAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "worth keeping"))["id"]!.GetValue<Guid>();
        using var forwarded = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks("the note"));
        var copy = (await ReadJsonAsync(forwarded))["copies"]![0]!["messageId"]!.GetValue<Guid>();

        using var reaction = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{copy}/reactions/%F0%9F%91%8D", Alice, null);
        using var pin = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{copy}/pin", Alice, null);
        using var quoted = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{other}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "agreed", replyToMessageId = copy });
        using var pins = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{other}/pins", Bob);

        reaction.StatusCode.Should().Be(HttpStatusCode.NoContent);
        pin.StatusCode.Should().Be(HttpStatusCode.NoContent);
        quoted.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(quoted))["replyTo"]!["text"]!.GetValue<string>().Should().Be("the note");
        var pinned = (await ReadJsonAsync(pins))["items"]![0]!;
        pinned["id"]!.GetValue<Guid>().Should().Be(copy);
        pinned["forward"]!["text"]!.GetValue<string>().Should().Be("worth keeping");
        (await MessageAsync(organizationId, other, copy, Bob))["reactions"]![0]!["count"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Forward_AdvancesTheForwardersReadStateInEachTargetAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        var copy = await ForwardToAsync(organizationId, original, Alice, other);

        var state = await QuerySingleAsync("SELECT last_read_seq FROM messaging.read_states WHERE org_id = $1 AND account_id = $2 AND conversation_id = $3", organizationId, alice, other);
        var seq = (long)(await QuerySingleAsync("SELECT seq FROM messaging.messages WHERE id = $1", copy[other]))[0]!;
        state.Should().Equal(seq);
    }

    [Fact]
    public async Task Forward_WritesAMessagePostedEventWithIdsOnlyAsync()
    {
        var (organizationId, general, other, _, bob) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "SECRETMARKER"))["id"]!.GetValue<Guid>();
        using var response = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks("NOTEMARKER"));
        var copy = (await ReadJsonAsync(response))["copies"]![0]!["messageId"]!.GetValue<Guid>();

        var events = (await OutboxAsync(organizationId)).Where(entry => entry.Type == "messaging.message-posted.v1" && entry.Payload["message_id"]!.GetValue<Guid>() == copy).ToList();

        var posted = events.Should().ContainSingle().Subject.Payload;
        posted["channel_id"]!.GetValue<Guid>().Should().Be(other);
        posted["author_account_id"]!.GetValue<Guid>().Should().Be(bob);
        posted.ToJsonString().Should().NotContain("SECRETMARKER").And.NotContain("NOTEMARKER");
    }

    [Fact]
    public async Task Forward_ToAnArchivedTarget_IsTheSameNotFoundAsAnUnknownOneAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        using (var archived = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{other}/archive", Alice, new { }))
        {
            archived.EnsureSuccessStatusCode();
        }

        using var response = await ForwardAsync(organizationId, original, Alice, [new { conversationId = general }, new { conversationId = other }]);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.NotFound, "messaging.conversation_not_found"));
        (await ReadJsonAsync(response))["target"]!.GetValue<int>().Should().Be(1);
        (await CopyCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Forward_ToAThread_IsTheSameNotFoundAsAnUnknownOneAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var root = (await SendMessageAsync(organizationId, general, Alice, "root"))["id"]!.GetValue<Guid>();
        var threadId = (await ReplyInThreadAsync(organizationId, general, root, Alice, "[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"r\"}]}]"))["threadId"]!.GetValue<Guid>();

        using var response = await ForwardAsync(organizationId, root, Alice, [new { conversationId = other }, new { conversationId = threadId }]);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.NotFound, "messaging.conversation_not_found"));
        (await ReadJsonAsync(response))["target"]!.GetValue<int>().Should().Be(1);
        (await CopyCountAsync(organizationId)).Should().Be(0);
    }
}
