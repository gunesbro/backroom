using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Modules.Realtime.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Phase 2 step 11 (docs/contracts/phase-2.md, flow 3 "Read state" and "Unread", flow 2 "Seen"; docs/adr/0011) with <c>Features:ReadState</c>
/// on: <c>PUT .../read-state</c> (automatic reads forward only and only with the current version, explicit marks win), sends advancing the
/// sender's read state, unread counts in the conversation list, mark all read, the seen list and count for the author, and the seen
/// fan-out to the affected authors only.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ReadStateTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private static readonly string s_epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    protected override bool ReadStateEnabled => true;

    [Fact]
    public async Task Put_AutoReadForward_StoresItAndAnnouncesItToTheReadersOwnAccountGroupAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        await SendAsync(organizationId, channelId, "one");
        await SendAsync(organizationId, channelId, "two");

        using var response = await PutReadStateAsync(organizationId, channelId, Bob, lastReadSeq: 2, version: 0, mode: "auto");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(response);
        body["lastReadSeq"]!.GetValue<long>().Should().Be(2);
        body["version"]!.GetValue<long>().Should().Be(0);
        body["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        (await RowAsync(bob, channelId)).Should().Equal(2L, 2L, 0L);
        Publisher.ReadStates.Should().ContainSingle().Which.Should().Be(new ReadStateChangedPayload(organizationId, bob, channelId, 2, 0, s_epoch));
    }

    [Fact]
    public async Task Put_AutoReadBackwards_ChangesNothingAndAnnouncesNothingAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        await SendAsync(organizationId, channelId, "one");
        await SendAsync(organizationId, channelId, "two");
        using (await PutReadStateAsync(organizationId, channelId, Bob, 2, 0, "auto"))
        {
        }

        using var response = await PutReadStateAsync(organizationId, channelId, Bob, 1, 0, "auto");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(response))["lastReadSeq"]!.GetValue<long>().Should().Be(2, "automatic reads only move forward");
        (await RowAsync(bob, channelId)).Should().Equal(2L, 2L, 0L);
        Publisher.ReadStates.Should().HaveCount(1);
    }

    [Fact]
    public async Task Put_ExplicitMarkUnread_WinsOverAnOlderAutomaticReadFromAnotherDeviceAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        for (var index = 0; index < 4; index++)
        {
            await SendAsync(organizationId, channelId, $"message {index}");
        }

        using (await PutReadStateAsync(organizationId, channelId, Bob, 4, 0, "auto"))
        {
        }

        // The phone marks message 2 unread; the laptop, which still holds version 0, then reports an automatic read of 4.
        using var markUnread = await PutReadStateAsync(organizationId, channelId, Bob, 1, null, "explicit");
        using var stale = await PutReadStateAsync(organizationId, channelId, Bob, 4, 0, "auto");

        markUnread.StatusCode.Should().Be(HttpStatusCode.OK);
        var marked = await ReadJsonAsync(markUnread);
        marked["lastReadSeq"]!.GetValue<long>().Should().Be(1);
        marked["version"]!.GetValue<long>().Should().Be(1);
        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await ReadJsonAsync(stale);
        problem["code"]!.GetValue<string>().Should().Be("messaging.read_state_stale");
        problem["lastReadSeq"]!.GetValue<long>().Should().Be(1, "the answer carries the current state for the client to adopt");
        problem["version"]!.GetValue<long>().Should().Be(1);
        problem["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        (await RowAsync(bob, channelId)).Should().Equal(new object?[] { 1L, 4L, 1L }, "mark unread does not take back seen");
        Publisher.ReadStates.Select(state => (state.LastReadSeq, state.Version)).Should().Equal((4L, 0L), (1L, 1L));

        // With the current version the device reads forward again.
        using var adopted = await PutReadStateAsync(organizationId, channelId, Bob, 3, 1, "auto");
        adopted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowAsync(bob, channelId)).Should().Equal(3L, 4L, 1L);
    }

    [Fact]
    public async Task Put_ConcurrentFirstReadsFromTwoDevices_KeepTheFurthestAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        await SeedMessagesAsync(organizationId, channelId, await AccountAsync(Alice), 20);
        // Bob's token first: the test base caches it in a plain dictionary.
        await ListAsync(organizationId, Bob);

        var reads = await Task.WhenAll(Enumerable.Range(1, 20).Select(position => PutReadStateAsync(organizationId, channelId, Bob, position, 0, "auto")));

        foreach (var read in reads)
        {
            read.StatusCode.Should().Be(HttpStatusCode.OK, "a read that lost the race for the first row locks the row the other wrote");
            read.Dispose();
        }

        (await RowAsync(bob, channelId)).Should().Equal(20L, 20L, 0L);
    }

    [Fact]
    public async Task Put_ExplicitMarkRead_SetsTheValueAndBumpsTheVersionEachTimeAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        await SendAsync(organizationId, channelId, "one");

        using var first = await PutReadStateAsync(organizationId, channelId, Bob, 1, null, "explicit");
        using var second = await PutReadStateAsync(organizationId, channelId, Bob, 1, 99, "explicit");

        (await ReadJsonAsync(first))["version"]!.GetValue<long>().Should().Be(1);
        (await ReadJsonAsync(second))["version"]!.GetValue<long>().Should().Be(2, "an explicit change ignores the version it names");
        (await RowAsync(bob, channelId)).Should().Equal(new object?[] { 1L, 0L, 2L }, "an explicit mark read does not claim the message was seen (owner decision 20)");
        Publisher.ReadStates.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(null, 1L)]
    [InlineData("8", 1L)]
    [InlineData("7", 3L)]
    public async Task Put_WithoutTheCurrentEpochOrAheadOfTheCounter_AsksForAResyncAsync(string? epoch, long lastReadSeq)
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        await SendAsync(organizationId, channelId, "one");
        await SendAsync(organizationId, channelId, "two");

        using var response = await SendAsync(
            HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{channelId}/read-state", Bob, new { epoch, lastReadSeq, version = 0, mode = "auto" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("messaging.resync_required");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.read_states WHERE conversation_id = $1 AND account_id = $2", channelId, await AccountAsync(Bob))).Should().Equal(0L);
    }

    [Theory]
    [InlineData("AUTO", 1L, 0L, "mode")]
    [InlineData(null, 1L, 0L, "mode")]
    [InlineData("auto", -1L, 0L, "last_read_seq")]
    [InlineData("auto", 1L, null, "version")]
    public async Task Put_WithAnInvalidBody_IsRefusedAsync(string? mode, long? lastReadSeq, long? version, string reason)
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        await SendAsync(organizationId, channelId, "one");

        using var response = await PutReadStateAsync(organizationId, channelId, Bob, lastReadSeq, version, mode);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        problem["code"]!.GetValue<string>().Should().Be("messaging.read_state_invalid");
        problem["reason"]!.GetValue<string>().Should().Be(reason);
    }

    [Fact]
    public async Task Put_WithoutAConfirmedEpoch_Answers503Async()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        await SendAsync(organizationId, channelId, "one");
        CellEpoch.Epoch = null;

        using var put = await PutReadStateAsync(organizationId, channelId, Bob, 1, 0, "auto");
        using var markAll = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Bob);

        foreach (var response in new[] { put, markAll, list })
        {
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await ErrorCodeAsync(response)).Should().Be("cell.epoch_unconfirmed");
        }
    }

    [Fact]
    public async Task Send_AdvancesTheSendersReadStateWithoutBumpingTheVersionAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        await SendAsync(organizationId, channelId, "from alice");
        using (await PutReadStateAsync(organizationId, channelId, Bob, 0, null, "explicit"))
        {
        }

        await SendAsync(organizationId, channelId, "bob answers", Bob);

        (await RowAsync(bob, channelId)).Should().Equal(new object?[] { 2L, 0L, 1L }, "a send does not mark the messages before it seen");
        Publisher.ReadStates.Should().HaveCount(1, "a send announces no read state: the sender's devices advance on their own MessagePosted");

        // The version stays, so the other device's automatic read with version 1 still applies.
        using var auto = await PutReadStateAsync(organizationId, channelId, Bob, 2, 1, "auto");
        auto.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ConversationList_CountsUnreadMessagesOfOthersThatAreNotDeletedAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        await SendAsync(organizationId, channelId, "one");
        await SendAsync(organizationId, channelId, "two");
        var deleted = await SendAsync(organizationId, channelId, "three");
        await DeleteAsync(channelId, deleted);
        using (await PutReadStateAsync(organizationId, channelId, Bob, 1, 0, "auto"))
        {
        }

        var page = await ListAsync(organizationId, Bob);

        page["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        var state = ItemOf(page, channelId)["readState"]!;
        state["lastReadSeq"]!.GetValue<long>().Should().Be(1);
        state["version"]!.GetValue<long>().Should().Be(0);
        state["unreadCount"]!.GetValue<int>().Should().Be(1, "message 2 is unread; message 3 is deleted");

        // Alice's own messages are never unread for her, even without a row.
        ItemOf(await ListAsync(organizationId, Alice), channelId)["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task ConversationList_CapsTheUnreadCountAt100Async()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        await SeedMessagesAsync(organizationId, channelId, await AccountAsync(Alice), 150);

        var state = ItemOf(await ListAsync(organizationId, Bob), channelId)["readState"]!;

        state["unreadCount"]!.GetValue<int>().Should().Be(100);
        state["lastReadSeq"]!.GetValue<long>().Should().Be(0);
    }

    [Fact]
    public async Task ConversationList_WithoutARow_CountsFromWhereTheMembershipStartedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        await SendAsync(organizationId, channelId, "before bob");
        await SendAsync(organizationId, channelId, "also before bob");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        await SendAsync(organizationId, channelId, "after bob joined");

        var state = ItemOf(await ListAsync(organizationId, Bob), channelId)["readState"]!;
        state["unreadCount"]!.GetValue<int>().Should().Be(1, "history from before joining is not unread");
        state["lastReadSeq"]!.GetValue<long>().Should().Be(2);
    }

    [Fact]
    public async Task MarkAllRead_MarksEveryConversationWithUnreadMessagesExplicitlyAndAnnouncesItOnceAsync()
    {
        var (organizationId, general) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        var random = await ChannelWithBobAsync(organizationId, "Random");
        var quiet = await ChannelWithBobAsync(organizationId, "Quiet");

        await SendAsync(organizationId, general, "one");
        await SendAsync(organizationId, general, "two");
        await SendAsync(organizationId, random, "three");
        using (await PutReadStateAsync(organizationId, random, Bob, 1, 0, "auto"))
        {
        }

        await SendAsync(organizationId, random, "four");
        Publisher.ReadStates.Should().HaveCount(1);

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowAsync(bob, general)).Should().Equal(new object?[] { 2L, 0L, 1L }, "mark all read does not move seen");
        (await RowAsync(bob, random)).Should().Equal(new object?[] { 2L, 1L, 1L }, "seen stays where the automatic read left it");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.read_states WHERE conversation_id = $1", quiet)).Should().Equal(new object?[] { 0L }, "nothing to mark");
        Publisher.ReadStates.Should().HaveCount(1, "mark all read announces no event per conversation");
        Publisher.Resets.Should().ContainSingle().Which.Should().Be(new ReadStatesResetPayload(organizationId, bob, s_epoch));
        (await ListAsync(organizationId, Bob))["items"]!.AsArray().Select(item => item!["readState"]!["unreadCount"]!.GetValue<int>())
            .Should().AllBeEquivalentTo(0);
    }

    [Fact]
    public async Task MarkAllRead_OverManyConversations_PublishesExactlyOneEventAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        // 1,200 conversations with an unread message each: two batches of the mark statement.
        await ExecuteAsync(
            """
            WITH created AS (
                INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
                SELECT gen_random_uuid(), $1, 'public_channel', 'c' || i, 'c' || i, $2, now(), 2, 1, 1, now()
                FROM generate_series(1, 1200) AS i
                RETURNING id),
            members AS (
                INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
                SELECT $1, created.id, a.id, 'member', now(), 0, $2 FROM created CROSS JOIN (VALUES ($2::uuid), ($3::uuid)) AS a(id))
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, created.id, 1, 1, $2, gen_random_uuid(), 'seeded',
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now()
            FROM created
            """,
            organizationId, alice, bob);

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.read_states WHERE account_id = $1 AND last_read_seq = 1 AND version = 1", bob)).Should().Equal(1200L);
        Publisher.Resets.Should().ContainSingle().Which.Should().Be(new ReadStatesResetPayload(organizationId, bob, s_epoch));
        Publisher.ReadStates.Should().BeEmpty();
    }

    [Fact]
    public async Task MarkAllRead_WithNothingUnread_PublishesNothingAsync()
    {
        var (organizationId, _) = await JoinedChannelAsync();

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        Publisher.Resets.Should().BeEmpty();
    }

    [Fact]
    public async Task Rejoin_ResetsTheReadStateToTheRejoinPointWithANewVersionAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var bob = await AccountAsync(Bob);
        await SendAsync(organizationId, channelId, "one");
        using (await PutReadStateAsync(organizationId, channelId, Bob, 1, 0, "auto"))
        {
        }

        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        await SeedMessagesAsync(organizationId, channelId, await AccountAsync(Alice), 150);
        var joinedSeq = (long)(await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId))[0]!;

        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        await SendAsync(organizationId, channelId, "after the rejoin");

        (await RowAsync(bob, channelId)).Should().Equal(joinedSeq, 1L, 1L);
        var state = ItemOf(await ListAsync(organizationId, Bob), channelId)["readState"]!;
        state["unreadCount"]!.GetValue<int>().Should().Be(1, "history from while Bob was away is not unread");
        state["version"]!.GetValue<long>().Should().Be(1);
    }

    [Fact]
    public async Task MarkAllRead_TheSeventhInAMinute_IsRateLimitedAsync()
    {
        var (organizationId, _) = await JoinedChannelAsync();
        for (var index = 0; index < 6; index++)
        {
            using var allowed = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });
            allowed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var refused = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(refused)).Should().Be("messaging.rate_limited");
        refused.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task Seen_InAChannel_GivesTheAuthorACountOnlyAndOthersNothingAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "did you see this?");
        await SendAsync(organizationId, channelId, "and this?");
        var silent = await AddSilentMemberAsync(organizationId);
        await ExecuteAsync(
            "INSERT INTO messaging.read_states (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at) VALUES ($1, $2, $3, 0, 1, 1, now())",
            organizationId, silent, channelId);
        using (await PutReadStateAsync(organizationId, channelId, Bob, 2, 0, "auto"))
        {
        }

        using var author = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Alice);
        using var reader = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Bob);

        author.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(author);
        body["count"]!.GetValue<int>().Should().Be(2, "Bob read it, and the silent member saw it before marking it unread; Alice herself does not count");
        body.AsObject().ContainsKey("accounts").Should().BeFalse("a channel gives a count, never names");
        reader.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(reader)).Should().Be("messaging.not_author");
        Publisher.Seen.Should().BeEmpty("channels get no live seen events");
    }

    [Theory]
    [InlineData("dm")]
    [InlineData("group_dm")]
    [Trait("Category", "Privacy")]
    public async Task Seen_InADirectConversation_NamesWhoSawItToTheAuthorOnlyAsync(string kind)
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var conversationId = await DirectAsync(organizationId, kind, alice, bob);
        var messageId = await SendAsync(organizationId, conversationId, "between us");

        var before = await SeenJsonAsync(organizationId, messageId, Alice);
        using (await PutReadStateAsync(organizationId, conversationId, Bob, 1, 0, "auto"))
        {
        }

        var after = await SeenJsonAsync(organizationId, messageId, Alice);
        using var bobAsks = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Bob);

        before["accounts"]!.AsArray().Should().BeEmpty();
        after["accounts"]!.AsArray().Select(account => account!.GetValue<Guid>()).Should().Equal(bob);
        after.AsObject().ContainsKey("count").Should().BeFalse();
        bobAsks.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        Publisher.Seen.Should().ContainSingle().Which.Should().Be((alice, new SeenChangedPayload(organizationId, conversationId, bob, 1, s_epoch)));
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task SeenChanged_WhenGroupDmReaderAdvances_ReachesOnlyAffectedAuthorsAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var dave = await AddSilentMemberAsync(organizationId);
        var conversationId = await DirectAsync(organizationId, "group_dm", alice, bob, carol, dave);
        await SendAsync(organizationId, conversationId, "alice 1");
        await SeedMessagesAsync(organizationId, conversationId, carol, 1);
        await SendAsync(organizationId, conversationId, "alice 3");
        await SeedMessagesAsync(organizationId, conversationId, carol, 1);
        var deleted = await SendAsync(organizationId, conversationId, "alice 5, deleted");
        await DeleteAsync(conversationId, deleted);
        await SeedMessagesAsync(organizationId, conversationId, dave, 1);

        // Only what Bob's reads announce counts below (sends never announce seen, owner decision 20; the count is kept as a guard).
        var earlier = Publisher.Seen.Count;

        // Bob reads up to Carol's second message (4); Dave's message (7) stays unseen.
        using var response = await PutReadStateAsync(organizationId, conversationId, Bob, 4, 0, "auto");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Publisher.Seen.Skip(earlier).Should().BeEquivalentTo(
            [
                (alice, new SeenChangedPayload(organizationId, conversationId, bob, 3, s_epoch)),
                (carol, new SeenChangedPayload(organizationId, conversationId, bob, 4, s_epoch)),
            ],
            "only authors of messages in the newly seen range are told, each up to their own newest message there");
        Publisher.Seen.Skip(earlier).Should().NotContain(entry => entry.Recipient == dave, "a third participant with nothing in the range receives nothing");
        Publisher.Seen.Skip(earlier).Should().NotContain(entry => entry.Recipient == bob, "the reader is not told about themselves");

        // Reading further covers the deleted message (nothing to tell) and Dave's.
        using (await PutReadStateAsync(organizationId, conversationId, Bob, 7, 0, "auto"))
        {
        }

        Publisher.Seen.Skip(earlier + 2).Should().ContainSingle().Which.Should().Be((dave, new SeenChangedPayload(organizationId, conversationId, bob, 7, s_epoch)));
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task Send_InADm_DoesNotMarkTheOtherPersonsMessagesSeenAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var conversationId = await DirectAsync(organizationId, "dm", alice, bob);
        var messageId = await SendAsync(organizationId, conversationId, "hi bob");

        await SendAsync(organizationId, conversationId, "hi alice", Bob);

        Publisher.Seen.Should().BeEmpty("only messages shown count as seen (owner decision 20)");
        (await SeenJsonAsync(organizationId, messageId, Alice))["accounts"]!.AsArray().Should().BeEmpty();
    }

    [Theory]
    [InlineData("mark-read")]
    [InlineData("mark-all-read")]
    [Trait("Category", "Privacy")]
    public async Task ExplicitMarkRead_InADm_LeavesSeenAndAnAutomaticReadAfterwardsStillAdvancesItAsync(string how)
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var conversationId = await DirectAsync(organizationId, "dm", alice, bob);
        var first = await SendAsync(organizationId, conversationId, "one");
        await SendAsync(organizationId, conversationId, "two");

        if (how == "mark-read")
        {
            using var marked = await PutReadStateAsync(organizationId, conversationId, Bob, 2, null, "explicit");
            marked.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        else
        {
            using var marked = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { });
            marked.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await RowAsync(bob, conversationId)).Should().Equal(new object?[] { 2L, 0L, 1L }, "marking read resets the count but claims nothing was seen");
        Publisher.Seen.Should().BeEmpty();
        (await SeenJsonAsync(organizationId, first, Alice))["accounts"]!.AsArray().Should().BeEmpty();

        // The conversation is then shown: the automatic read (current version, same position) moves seen.
        using var shown = await PutReadStateAsync(organizationId, conversationId, Bob, 2, 1, "auto");

        shown.StatusCode.Should().Be(HttpStatusCode.OK);
        (await RowAsync(bob, conversationId)).Should().Equal(2L, 2L, 1L);
        Publisher.Seen.Should().ContainSingle().Which.Should().Be((alice, new SeenChangedPayload(organizationId, conversationId, bob, 2, s_epoch)));
        (await SeenJsonAsync(organizationId, first, Alice))["accounts"]!.AsArray().Select(account => account!.GetValue<Guid>()).Should().Equal(bob);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task Put_StaleAutomaticRead_StillAdvancesSeenButNotTheReadPositionAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var conversationId = await DirectAsync(organizationId, "dm", alice, bob);
        var first = await SendAsync(organizationId, conversationId, "one");
        await SendAsync(organizationId, conversationId, "two");
        await SendAsync(organizationId, conversationId, "three");
        using (await PutReadStateAsync(organizationId, conversationId, Bob, 3, null, "explicit"))
        {
        }

        // A device that still holds version 0 reports that messages up to 2 were shown.
        using var stale = await PutReadStateAsync(organizationId, conversationId, Bob, 2, 0, "auto");

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await ReadJsonAsync(stale);
        problem["code"]!.GetValue<string>().Should().Be("messaging.read_state_stale");
        problem["lastReadSeq"]!.GetValue<long>().Should().Be(3);
        problem["version"]!.GetValue<long>().Should().Be(1);
        (await RowAsync(bob, conversationId)).Should().Equal(new object?[] { 3L, 2L, 1L }, "seen moved and was committed; the read position did not");
        Publisher.Seen.Should().ContainSingle().Which.Should().Be((alice, new SeenChangedPayload(organizationId, conversationId, bob, 2, s_epoch)));
        Publisher.ReadStates.Should().HaveCount(1, "only the explicit mark changed the read state");
        (await SeenJsonAsync(organizationId, first, Alice))["accounts"]!.AsArray().Select(account => account!.GetValue<Guid>()).Should().Equal(bob);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task SeenChanged_ForAnAuthorWhoLeftTheGroupDm_IsNotSentAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var conversationId = await DirectAsync(organizationId, "group_dm", alice, bob, carol);
        await SeedMessagesAsync(organizationId, conversationId, carol, 1);
        await SendAsync(organizationId, conversationId, "alice 2");
        await ExecuteAsync(
            "UPDATE messaging.conversation_members SET left_at = now() WHERE conversation_id = $1 AND account_id = $2", conversationId, carol);

        using var read = await PutReadStateAsync(organizationId, conversationId, Bob, 2, 0, "auto");

        read.StatusCode.Should().Be(HttpStatusCode.OK);
        Publisher.Seen.Should().ContainSingle("someone who left learns nothing more about the conversation")
            .Which.Should().Be((alice, new SeenChangedPayload(organizationId, conversationId, bob, 2, s_epoch)));
    }

    [Theory]
    [InlineData("private_channel", SystemRoles.Owner)]
    [InlineData("private_channel", SystemRoles.Admin)]
    [InlineData("dm", SystemRoles.Owner)]
    [InlineData("dm", SystemRoles.Admin)]
    [InlineData("group_dm", SystemRoles.Owner)]
    [InlineData("group_dm", SystemRoles.Admin)]
    [Trait("Category", "Privacy")]
    public async Task ReadStateAndSeen_ForOwnerOrAdminWhoIsNotAParticipant_AnswerLikeUnknownAndChangeNothingAsync(string kind, string role)
    {
        // Alice owns the organization. For the Owner case Bob (a Member) holds the conversation and Alice is outside; for the Admin case
        // Alice holds it and Bob, an Admin, is outside.
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, role == SystemRoles.Owner ? SystemRoles.Member : SystemRoles.Admin);
        var (insider, outsider) = role == SystemRoles.Owner ? (Bob, Alice) : (Alice, Bob);
        var insiderId = await AccountAsync(insider);
        var other = await AddSilentMemberAsync(organizationId);
        var conversationId = kind == "private_channel"
            ? await CreatePrivateChannelAsync(organizationId, insider, "Secret", other)
            : await DirectAsync(organizationId, kind, insiderId, other);
        var messageId = await SendAsync(organizationId, conversationId, "between us", insider);
        using var unknown = await PutReadStateAsync(organizationId, Guid.CreateVersion7(), outsider, 1, 0, "auto");
        using var unknownSeen = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{Guid.CreateVersion7()}/seen", outsider);

        using var put = await PutReadStateAsync(organizationId, conversationId, outsider, 1, 0, "auto");
        using var seen = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", outsider);
        using var markAll = await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", outsider, new { });
        var listed = await ListAsync(organizationId, outsider);

        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemWithoutTraceAsync(put)).Should().Be(await ProblemWithoutTraceAsync(unknown), "the answer of a conversation that does not exist");
        seen.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ProblemWithoutTraceAsync(seen)).Should().Be(await ProblemWithoutTraceAsync(unknownSeen), "the answer of a message that does not exist");
        (await ErrorCodeAsync(seen)).Should().Be("messaging.message_not_found");
        markAll.StatusCode.Should().Be(HttpStatusCode.NoContent);
        listed["items"]!.AsArray().Should().NotContain(item => item!["id"]!.GetValue<Guid>() == conversationId);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.read_states WHERE conversation_id = $1 AND account_id <> $2", conversationId, insiderId))
            .Should().Equal(new object?[] { 0L }, "an outsider's request writes nothing, mark all read included");
        Publisher.Seen.Should().BeEmpty();
        Publisher.ReadStates.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task ReadState_OfOnePerson_IsNeverReadOrWrittenForAnotherAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var alice = await AccountAsync(Alice);
        await SeedMessagesAsync(organizationId, channelId, await AddSilentMemberAsync(organizationId), 5);
        using (await PutReadStateAsync(organizationId, channelId, Alice, 1, null, "explicit"))
        {
        }

        using (await PutReadStateAsync(organizationId, channelId, Bob, 5, 0, "auto"))
        {
        }

        using (await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { }))
        {
        }

        (await RowAsync(alice, channelId)).Should().Equal(1L, 0L, 1L);
        ItemOf(await ListAsync(organizationId, Alice), channelId)["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(4);
        ItemOf(await ListAsync(organizationId, Bob), channelId)["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(0);
        var bob = await AccountAsync(Bob);
        Publisher.ReadStates.Should().OnlyContain(state => state.AccountId == alice || state.AccountId == bob);
        Publisher.ReadStates.Where(state => state.AccountId == alice).Should().ContainSingle("Bob's requests announce nothing to Alice");
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task ReadStateAndSeen_OfAnotherOrganization_AnswerLikeUnknownAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "elsewhere");
        var otherOrganization = await ProvisionForAsync(Alice);

        using var put = await PutReadStateAsync(otherOrganization, channelId, Alice, 1, 0, "auto");
        using var seen = await GetAsync($"/api/v1/orgs/{otherOrganization}/messages/{messageId}/seen", Alice);

        put.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(put)).Should().Be("messaging.conversation_not_found");
        seen.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(seen)).Should().Be("messaging.message_not_found");
    }

    [Fact]
    public async Task Seen_OfADeletedMessage_IsNotFoundAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        var messageId = await SendAsync(organizationId, channelId, "gone");
        await DeleteAsync(channelId, messageId);

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
    }

    [Fact]
    public async Task Logs_OfReadStateRequests_CarryNoContentAsync()
    {
        var (organizationId, channelId) = await JoinedChannelAsync();
        await SendAsync(organizationId, channelId, "a secret sentence");
        using (await PutReadStateAsync(organizationId, channelId, Bob, 1, 0, "auto"))
        {
        }

        using (await PostAsync($"/api/v1/orgs/{organizationId}/read-states/mark-all-read", Bob, new { }))
        {
        }

        Logs.Entries.Should().NotContain(line => line.Contains("a secret sentence", StringComparison.Ordinal));
    }

    private static async Task<string> ProblemWithoutTraceAsync(HttpResponseMessage response)
    {
        var problem = (await ReadJsonAsync(response)).AsObject();
        problem.Remove("traceId");
        return problem.ToJsonString();
    }

    private static JsonNode ItemOf(JsonNode page, Guid conversationId) =>
        page["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == conversationId)!;

    private async Task<JsonNode> ListAsync(Guid organizationId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    private async Task<JsonNode> SeenJsonAsync(Guid organizationId, Guid messageId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    private Task<HttpResponseMessage> PutReadStateAsync(Guid organizationId, Guid conversationId, string username, long? lastReadSeq, long? version, string? mode) =>
        SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/read-state", username, new { epoch = s_epoch, lastReadSeq, version, mode });

    private async Task<object?[]> RowAsync(Guid accountId, Guid conversationId) =>
        await QuerySingleAsync("SELECT last_read_seq, seen_seq, version FROM messaging.read_states WHERE account_id = $1 AND conversation_id = $2", accountId, conversationId);

    private async Task<Guid> SendAsync(Guid organizationId, Guid conversationId, string text, string author = Alice) =>
        (await SendMessageAsync(organizationId, conversationId, author, text))["id"]!.GetValue<Guid>();

    /// <summary>A DM or group DM written straight to the tables (their creation route is step 8).</summary>
    private async Task<Guid> DirectAsync(Guid organizationId, string kind, params Guid[] members)
    {
        var conversationId = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO messaging.conversations (id, org_id, kind, created_by, created_at, member_count) VALUES ($1, $2, $3, $4, now(), $5)",
            conversationId, organizationId, kind, members[0], members.Length);
        foreach (var member in members)
        {
            await ExecuteAsync(
                "INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by) VALUES ($1, $2, $3, 'member', now(), 0, $4)",
                organizationId, conversationId, member, members[0]);
        }

        return conversationId;
    }

    /// <summary>Messages by an account that does not sign in, written the way a send writes them (the next change number is the seq).</summary>
    private Task SeedMessagesAsync(Guid organizationId, Guid conversationId, Guid authorAccountId, int count) => ExecuteAsync(
        """
        WITH change AS (
            UPDATE messaging.conversations SET change_seq = change_seq + $4, last_message_seq = change_seq + $4, last_message_at = now()
            WHERE id = $2 RETURNING change_seq - $4 AS first)
        INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
        SELECT gen_random_uuid(), $1, $2, change.first + n, change.first + n, $3, gen_random_uuid(), 'seeded',
            '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now()
        FROM change, generate_series(1, $4) AS n
        """,
        organizationId, conversationId, authorAccountId, count);

    /// <summary>A public channel Alice created with Bob as a member from the start (no join, so its first message is number 1).</summary>
    private async Task<(Guid OrganizationId, Guid ChannelId)> JoinedChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        return (organizationId, await ChannelWithBobAsync(organizationId, "General"));
    }

    private async Task<Guid> ChannelWithBobAsync(Guid organizationId, string name)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/channels", Alice, new { name, memberAccountIds = new[] { await AccountAsync(Bob) } });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }
}
