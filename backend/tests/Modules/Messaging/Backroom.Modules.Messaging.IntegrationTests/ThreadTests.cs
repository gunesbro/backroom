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
/// Phase 2 step 12 (docs/contracts/phase-2.md, flow 1 "Threads", flow 3 "Thread followers", "Server details (step 12)"): replies create a
/// thread on the first reply, count on the root in the same transaction with a number of the parent, are idempotent, are read through the
/// thread's id with the parent's read access, and announce <c>MessagePosted.v2</c> and <c>ThreadSummaryChanged</c> to the parent's group.
/// Followers, the followed threads list and the thread's own read state. <c>Features:MessageSync</c> stays off here on purpose: replies are
/// announced as v2 whatever it says.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ThreadTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private static readonly string s_epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    protected override bool ThreadsEnabled => true;

    protected override bool RichTextEnabled => true;

    protected override bool MessageEditEnabled => true;

    protected override bool ReadStateEnabled => true;

    protected override bool MessageReactionsEnabled => true;

    protected override bool MessagePinsEnabled => true;

    protected override bool MessageReplyEnabled => true;

    [Fact]
    public async Task Reply_FirstReply_CreatesTheThreadCountsOnTheRootAndAnnouncesToTheParentAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var rootId = await SendAsync(organizationId, channelId, "root");

        using var response = await ReplyAsync(organizationId, channelId, rootId, Alice, "first reply");

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadJsonAsync(response);
        var threadId = body["threadId"]!.GetValue<Guid>();
        var reply = body["message"]!;
        reply["seq"]!.GetValue<long>().Should().Be(1);
        reply["text"]!.GetValue<string>().Should().Be("first reply");
        reply["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        (await QuerySingleAsync("SELECT kind, parent_conversation_id, root_message_id, change_seq, last_message_seq FROM messaging.conversations WHERE id = $1", threadId))
            .Should().Equal("thread", channelId, rootId, 1L, 1L);
        (await QuerySingleAsync("SELECT thread_id, reply_count, last_reply_at IS NOT NULL, version_seq FROM messaging.messages WHERE id = $1", rootId))
            .Should().Equal(threadId, 1, true, 2L);
        (await QuerySingleAsync("SELECT change_seq, last_message_seq FROM messaging.conversations WHERE id = $1", channelId))
            .Should().Equal(new object?[] { 2L, 1L }, "the summary takes a number of the channel; a reply is no new channel message");

        var posted = Publisher.MessagesV2.Should().ContainSingle("replies are always MessagePosted.v2").Which;
        posted.ConversationId.Should().Be(channelId, "thread events go to the parent's group");
        posted.ThreadId.Should().Be(threadId);
        posted.ChangeSeq.Should().Be(1);
        posted.Message.Seq.Should().Be(1);
        posted.Epoch.Should().Be(s_epoch);
        Publisher.Messages.Should().ContainSingle("only the root (sent while Features:MessageSync is off) is announced as MessagePosted").Which.Message.Id.Should().Be(rootId);
        var summary = Publisher.ThreadSummaries.Should().ContainSingle().Which;
        summary.Should().BeEquivalentTo(new ThreadSummaryChangedPayload(organizationId, channelId, rootId, threadId, 1, summary.LastReplyAt, 2, 2, s_epoch));

        var posted1 = (await OutboxAsync(organizationId)).Last(entry => entry.Type == "messaging.message-posted.v1").Payload;
        posted1["channel_id"]!.GetValue<Guid>().Should().Be(channelId);
        posted1["thread_id"]!.GetValue<Guid>().Should().Be(threadId);
        posted1["conversation_kind"]!.GetValue<string>().Should().Be("public_channel");
        posted1["seq"]!.GetValue<long>().Should().Be(1);
        posted1.ToJsonString().Should().NotContain("first reply");

        using var second = await ReplyAsync(organizationId, channelId, rootId, Alice, "second reply");
        (await ReadJsonAsync(second))["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        (await QuerySingleAsync("SELECT reply_count, version_seq FROM messaging.messages WHERE id = $1", rootId)).Should().Equal(2, 3L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE parent_conversation_id = $1", channelId)).Should().Equal(1L);
        (await QuerySingleAsync("SELECT last_read_seq FROM messaging.read_states WHERE account_id = $1 AND conversation_id = $2", alice, threadId))
            .Should().Equal(new object?[] { 2L }, "sending a reply moves the sender's own read state in the thread");
    }

    [Fact]
    public async Task Reply_RepeatedWithTheSameClientId_AnswersTheStoredReplyAndChangesNothingAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");
        var clientId = Guid.NewGuid();
        using var first = await ReplyAsync(organizationId, channelId, rootId, Alice, "once", clientMessageId: clientId);

        using var again = await ReplyAsync(organizationId, channelId, rootId, Alice, "once", clientMessageId: clientId, alsoSendToChannel: true);

        again.StatusCode.Should().Be(HttpStatusCode.OK);
        var stored = await ReadJsonAsync(first);
        var repeated = await ReadJsonAsync(again);
        repeated["message"]!["id"]!.GetValue<Guid>().Should().Be(stored["message"]!["id"]!.GetValue<Guid>());
        repeated["threadId"]!.GetValue<Guid>().Should().Be(stored["threadId"]!.GetValue<Guid>());
        (await QuerySingleAsync("SELECT reply_count FROM messaging.messages WHERE id = $1", rootId)).Should().Equal(1);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE kind = 'thread_broadcast' AND conversation_id = $1", channelId)).Should().Equal(0L);
        Publisher.MessagesV2.Should().ContainSingle();
    }

    [Fact]
    public async Task Reply_ConcurrentFirstReplies_CreateOneThreadAndCountBothAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");

        var replies = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => ReplyAsync(organizationId, channelId, rootId, Alice, $"racing {index}")));

        replies.Should().OnlyContain(response => response.StatusCode == HttpStatusCode.Created);
        var threads = new HashSet<Guid>();
        foreach (var response in replies)
        {
            threads.Add((await ReadJsonAsync(response))["threadId"]!.GetValue<Guid>());
            response.Dispose();
        }

        threads.Should().ContainSingle();
        (await QuerySingleAsync("SELECT reply_count FROM messaging.messages WHERE id = $1", rootId)).Should().Equal(4);
        (await QuerySingleAsync("SELECT count(*), max(seq) FROM messaging.messages WHERE conversation_id = $1", threads.Single())).Should().Equal(4L, 4L);
    }

    [Fact]
    public async Task Reply_ToRootsThatCannotHaveAThread_IsRefusedAndStoresNothingAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var otherChannel = await CreateChannelAsync(organizationId, Alice, "Other");
        var otherRoot = await SendAsync(organizationId, otherChannel, "elsewhere");
        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId, alsoSendToChannel: true);
        var replyId = await SingleIdAsync("SELECT id FROM messaging.messages WHERE conversation_id = $1", threadId);
        var rowId = await SingleIdAsync("SELECT id FROM messaging.messages WHERE kind = 'thread_broadcast' AND conversation_id = $1", channelId);
        var deletedRoot = await SendAsync(organizationId, channelId, "gone");
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{deletedRoot}", Alice, null))
        {
        }

        using var foreignRoot = await ReplyAsync(organizationId, channelId, otherRoot, Alice, "x");
        using var unknownRoot = await ReplyAsync(organizationId, channelId, Guid.CreateVersion7(), Alice, "x");
        using var inThread = await ReplyAsync(organizationId, threadId, replyId, Alice, "x");
        using var broadcastRoot = await ReplyAsync(organizationId, channelId, rowId, Alice, "x");
        using var deleted = await ReplyAsync(organizationId, channelId, deletedRoot, Alice, "x");
        using var direct = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "x" });

        foreach (var response in new[] { foreignRoot, unknownRoot })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
        }

        (await ReasonAsync(inThread)).Should().Be(("messaging.thread_invalid", "root.in_thread"));
        (await ReasonAsync(broadcastRoot)).Should().Be(("messaging.thread_invalid", "root.kind"));
        (await ReasonAsync(deleted)).Should().Be(("messaging.thread_invalid", "root.deleted"));
        (await ReasonAsync(direct)).Should().Be(("messaging.thread_invalid", "conversation.thread"));
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE kind = 'thread' AND org_id = $1", organizationId)).Should().Equal(1L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE conversation_id = $1", threadId)).Should().Equal(1L);
    }

    [Fact]
    public async Task Reply_ByAReaderWhoHasNotJoinedOrInAnArchivedChannel_IsRefusedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var rootId = await SendAsync(organizationId, channelId, "root");

        using var notJoined = await ReplyAsync(organizationId, channelId, rootId, Bob, "x");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        using var archived = await ReplyAsync(organizationId, channelId, rootId, Alice, "x");

        notJoined.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(notJoined)).Should().Be("messaging.not_a_member");
        archived.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(archived)).Should().Be("messaging.conversation_archived");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE kind = 'thread' AND org_id = $1", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task DeletingTheRoot_KeepsItsThreadUnderTheTombstoneAndRepliesContinueAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId);
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{rootId}", Alice, null))
        {
        }

        using var later = await ReplyAsync(organizationId, channelId, rootId, Alice, "still here");
        var history = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice);

        later.StatusCode.Should().Be(HttpStatusCode.Created);
        var root = history["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == rootId)!;
        root["deletedAt"].Should().NotBeNull();
        root["text"].Should().BeNull();
        root["authorAccountId"].Should().BeNull();
        root["thread"]!["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        root["thread"]!["replyCount"]!.GetValue<int>().Should().Be(2);
    }

    [Fact]
    public async Task ThreadMessages_AreReadThroughTheThreadIdWithPagingCatchUpAndTheSummaryOnTheRootAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId);
        using (await ReplyAsync(organizationId, channelId, rootId, Alice, "two"))
        using (await ReplyAsync(organizationId, channelId, rootId, Alice, "three"))
        {
        }

        // Bob reads the public channel without having joined it: the thread is readable to him as well.
        var newest = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/messages?limit=2", Bob);
        var older = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/messages?before={newest["next"]}&limit=2", Bob);
        var changed = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/messages?changed_after=1&epoch={s_epoch}", Bob);
        var channel = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Bob);

        Texts(newest).Should().Equal("three", "two");
        Texts(older).Should().Equal("reply");
        Texts(changed).Should().Equal("two", "three");
        var root = channel["items"]!.AsArray().Single()!;
        root["id"]!.GetValue<Guid>().Should().Be(rootId);
        root["kind"]!.GetValue<string>().Should().Be("text");
        root["thread"]!["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        root["thread"]!["replyCount"]!.GetValue<int>().Should().Be(3);
        root["thread"]!["lastReplyAt"].Should().NotBeNull();
        root["versionSeq"]!.GetValue<long>().Should().Be(4, "each reply took a channel number for the summary");
    }

    [Fact]
    public async Task AlsoSendToChannel_AddsAReferenceRowThatShowsTheReplyAndFollowsItsEditReactionsAndDeleteAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var alice = await AccountAsync(Alice);
        var rootId = await SendAsync(organizationId, channelId, "root");

        using var response = await ReplyAsync(organizationId, channelId, rootId, Alice, "for everyone", alsoSendToChannel: true);

        var body = await ReadJsonAsync(response);
        var threadId = body["threadId"]!.GetValue<Guid>();
        var replyId = body["message"]!["id"]!.GetValue<Guid>();
        var rowId = await SingleIdAsync("SELECT id FROM messaging.messages WHERE kind = 'thread_broadcast' AND conversation_id = $1", channelId);
        (await QuerySingleAsync("SELECT seq, text IS NULL, blocks IS NULL, broadcast_of_message_id, author_account_id FROM messaging.messages WHERE id = $1", rowId))
            .Should().Equal(3L, true, true, replyId, alice);
        (await QuerySingleAsync("SELECT change_seq, last_message_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(3L, 3L);
        var rowEvent = Publisher.MessagesV2.Single(payload => payload.Message.Id == rowId);
        rowEvent.ConversationId.Should().Be(channelId);
        rowEvent.ThreadId.Should().BeNull();
        rowEvent.Message.Kind.Should().Be("thread_broadcast");
        rowEvent.Message.Text.Should().Be("for everyone");
        var wire = System.Text.Json.Nodes.JsonNode.Parse(MessagePack.MessagePackSerializer.ConvertToJson(MessagePack.MessagePackSerializer.Serialize(rowEvent.Message.BroadcastOf!, cancellationToken: CancellationToken), cancellationToken: CancellationToken));
        wire!["rootMessageId"]!.GetValue<Guid>().Should().Be(rootId, "the key is on the wire");
        rowEvent.Message.BroadcastOf.Should().Be(new LiveBroadcast(replyId, threadId, rootId), "the live row names the thread root");

        var row = await ChannelItemAsync(organizationId, channelId, rowId);
        row["kind"]!.GetValue<string>().Should().Be("thread_broadcast");
        row["text"]!.GetValue<string>().Should().Be("for everyone");
        row["broadcastOf"]!["messageId"]!.GetValue<Guid>().Should().Be(replyId);
        row["broadcastOf"]!["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        row["broadcastOf"]!["rootMessageId"]!.GetValue<Guid>().Should().Be(rootId);

        // An edit of the reply (named by the row's id: the row stands for its reply) shows in the row and takes a channel number for it.
        using var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{rowId}", Alice, new
        {
            blocks = JsonNode.Parse("""[{"type":"paragraph","children":[{"type":"text","text":"edited"}]}]"""),
        });
        edit.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(edit))["id"]!.GetValue<Guid>().Should().Be(replyId);
        Publisher.Edited.Select(payload => (payload.ConversationId, payload.MessageId, payload.VersionSeq, payload.ThreadId))
            .Should().Equal((channelId, replyId, 2L, (Guid?)threadId), (channelId, rowId, 4L, (Guid?)null));
        var changed = await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?changed_after=3&epoch={s_epoch}", Alice);
        Texts(changed).Should().Equal("edited");
        changed["items"]![0]!["editedAt"].Should().NotBeNull();

        // A reaction named by the row is the reply's; the row shows it.
        using var react = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{rowId}/reactions/{Uri.EscapeDataString("\U0001F389")}", Alice, null);
        react.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT message_id FROM messaging.reactions WHERE account_id = $1 AND message_id IN ($2, $3)", alice, replyId, rowId)).Should().Equal(replyId);
        Publisher.Reactions.Select(payload => (payload.MessageId, payload.ThreadId)).Should().Equal((replyId, (Guid?)threadId), (rowId, (Guid?)null));
        var reacted = await ChannelItemAsync(organizationId, channelId, rowId);
        reacted["reactions"]![0]!["count"]!.GetValue<int>().Should().Be(1);
        reacted["reactions"]![0]!["reactedByMe"]!.GetValue<bool>().Should().BeTrue();

        // A pin named by the row is the reply's, in the thread; the row shows it.
        using var pin = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{rowId}/pin", Alice, null);
        pin.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT message_id, conversation_id FROM messaging.pins WHERE message_id IN ($1, $2)", replyId, rowId)).Should().Equal(replyId, threadId);
        Publisher.Pins.Select(payload => (payload.ConversationId, payload.MessageId, payload.ThreadId))
            .Should().Equal((channelId, replyId, (Guid?)threadId), (channelId, rowId, (Guid?)null));
        (await ChannelItemAsync(organizationId, channelId, rowId))["pinned"]!["by"]!.GetValue<Guid>().Should().Be(alice);

        // Deleting the row deletes the reply: both become tombstones.
        using var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{rowId}", Alice, null);
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE id IN ($1, $2) AND deleted_at IS NOT NULL", replyId, rowId)).Should().Equal(2L);
        Publisher.Deleted.Select(payload => (payload.ConversationId, payload.MessageId, payload.ThreadId))
            .Should().Equal((channelId, replyId, (Guid?)threadId), (channelId, rowId, (Guid?)null));
        var tombstone = await ChannelItemAsync(organizationId, channelId, rowId);
        tombstone["deletedAt"].Should().NotBeNull();
        tombstone["text"].Should().BeNull();
        tombstone["broadcastOf"].Should().BeNull();
    }

    [Fact]
    public async Task Followers_RootAuthorRepliersAndMentionedReaders_FollowAndSeeTheirUnreadRepliesAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        var mentioned = await AddSilentMemberAsync(organizationId);
        var rootId = await SendAsync(organizationId, channelId, "root");

        using var reply = await ReplyBlocksAsync(organizationId, channelId, rootId, Bob, $$"""
            [{"type":"paragraph","children":[{"type":"text","text":"look "},{"type":"mention","accountId":"{{mentioned}}"}]}]
            """);
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();

        (await QueryAsync("SELECT account_id FROM messaging.thread_followers WHERE thread_id = $1 AND NOT unfollowed", threadId))
            .Should().BeEquivalentTo([await AccountAsync(Alice), await AccountAsync(Bob), mentioned]);
        var alices = await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Alice);
        var item = alices["items"]!.AsArray().Should().ContainSingle().Which!;
        item["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        item["conversationId"]!.GetValue<Guid>().Should().Be(channelId);
        item["rootMessageId"]!.GetValue<Guid>().Should().Be(rootId);
        item["replyCount"]!.GetValue<int>().Should().Be(1);
        item["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(1, "Bob's reply is unread for the root's author");
        item["readState"]!["lastReadSeq"]!.GetValue<long>().Should().Be(0);
        alices["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        var bobs = await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Bob);
        bobs["items"]![0]!["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(0, "one's own replies are not unread");
        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads?unread=true", Bob))["items"]!.AsArray().Should().BeEmpty();

        // Alice reads the thread through its own read state.
        using var read = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{threadId}/read-state", Alice, new { epoch = s_epoch, lastReadSeq = 1, version = 0, mode = "auto" });
        read.StatusCode.Should().Be(HttpStatusCode.OK);
        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads?unread=true", Alice))["items"]!.AsArray().Should().BeEmpty();
        Publisher.ReadStates.Should().ContainSingle(payload => payload.ConversationId == threadId);
    }

    [Fact]
    public async Task ThreadFollowing_OnARoot_IsTheReadersOwnStateInEveryReadFormAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        var rootId = await SendAsync(organizationId, channelId, "root");
        var path = $"/api/v1/orgs/{organizationId}/conversations/{channelId}";
        (await ChannelItemAsync(organizationId, channelId, rootId))["thread"].Should().BeNull("a root without replies has no thread");

        // Alice replies: she follows as the replier. Bob never followed.
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId, Alice);
        (await FollowingAsync(path, rootId, Alice)).Should().BeTrue("the replier follows");
        (await FollowingAsync(path, rootId, Bob)).Should().BeFalse("Bob never followed; Alice's state is not his");

        // Every read form carries the same personal state.
        var around = await GetJsonAsync($"{path}/messages?around={rootId}&epoch={s_epoch}", Alice);
        around["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == rootId)!["thread"]!["following"]!.GetValue<bool>().Should().BeTrue();
        var changed = await GetJsonAsync($"{path}/messages?changed_after=0&epoch={s_epoch}", Bob);
        changed["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == rootId)!["thread"]!["following"]!.GetValue<bool>().Should().BeFalse();
        var forward = await GetJsonAsync($"{path}/messages?after=0&epoch={s_epoch}", Alice);
        forward["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == rootId)!["thread"]!["following"]!.GetValue<bool>().Should().BeTrue();
        using (await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{rootId}/pin", Alice, null))
        {
        }

        (await GetJsonAsync($"{path}/pins", Alice))["items"]![0]!["thread"]!["following"]!.GetValue<bool>().Should().BeTrue();
        (await GetJsonAsync($"{path}/pins", Bob))["items"]![0]!["thread"]!["following"]!.GetValue<bool>().Should().BeFalse();
        using var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{rootId}", Alice, new
        {
            blocks = JsonNode.Parse("""[{"type":"paragraph","children":[{"type":"text","text":"edited root"}]}]"""),
        });
        (await ReadJsonAsync(edit))["thread"]!["following"]!.GetValue<bool>().Should().BeTrue("the answer to an edit carries the editor's own state");

        // Alice unfollows; Bob follows: the flags swap, and nobody's state shows in the other's read.
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Alice, null))
        {
        }

        using (await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Bob, null))
        {
        }

        (await FollowingAsync(path, rootId, Alice)).Should().BeFalse("after an unfollow");
        (await FollowingAsync(path, rootId, Bob)).Should().BeTrue();
    }

    [Fact]
    public async Task ThreadFollowing_RepeatedSendOfTheRoot_CarriesTheSendersOwnStateAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var clientId = Guid.NewGuid();
        var path = $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages";
        using var first = await PostAsync(path, Alice, new { clientMessageId = clientId, text = "root" });
        var rootId = (await ReadJsonAsync(first))["id"]!.GetValue<Guid>();
        await ThreadOfAsync(organizationId, channelId, rootId, Alice);

        using var again = await PostAsync(path, Alice, new { clientMessageId = clientId, text = "root" });

        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(again))["thread"]!["following"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task ThreadFollowing_RootAuthorWhoDidNotReply_FollowsAutomaticallyAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        var rootId = await SendAsync(organizationId, channelId, "root");
        await ThreadOfAsync(organizationId, channelId, rootId, Bob);

        (await FollowingAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}", rootId, Alice)).Should().BeTrue("the root's author follows when the thread starts");
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task ThreadFollowing_NeverShowsAnotherAccountsStateAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId, Alice);
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Bob, null))
        {
        }

        // Alice follows, Bob explicitly unfollowed (a row with unfollowed set): each read shows only the reader's own state.
        (await FollowingAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}", rootId, Alice)).Should().BeTrue();
        (await FollowingAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}", rootId, Bob)).Should().BeFalse();
    }

    private async Task<bool> FollowingAsync(string conversationPath, Guid rootId, string username)
    {
        var page = await GetJsonAsync($"{conversationPath}/messages", username);
        return page["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == rootId)!["thread"]!["following"]!.GetValue<bool>();
    }

    [Fact]
    public async Task Unfollow_HidesTheThreadAndStaysUntilTheFollowerRepliesOrFollowsAgainAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId, Bob);

        using var unfollow = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Alice, null);
        using var unfollowAgain = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Alice, null);
        using (await ReplyAsync(organizationId, channelId, rootId, Bob, "another"))
        {
        }

        unfollow.StatusCode.Should().Be(HttpStatusCode.NoContent);
        unfollowAgain.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Alice))["items"]!.AsArray().Should().BeEmpty("another person's reply does not undo an unfollow");

        using (await ReplyAsync(organizationId, channelId, rootId, Alice, "me again"))
        {
        }

        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Alice))["items"]!.AsArray().Should().ContainSingle("one's own reply follows again");
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Alice, null))
        {
        }

        using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Alice, null);
        using var followAgain = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Alice, null);
        follow.StatusCode.Should().Be(HttpStatusCode.NoContent);
        followAgain.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Alice))["items"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task ThreadsList_PagesNewestReplyFirstWithAnOpaqueCursorAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var threads = new List<Guid>();
        for (var index = 0; index < 3; index++)
        {
            var rootId = await SendAsync(organizationId, channelId, $"root {index}");
            threads.Add(await ThreadOfAsync(organizationId, channelId, rootId));
        }

        var first = await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads?limit=2", Alice);
        var second = await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads?limit=2&after={first["next"]}", Alice);
        using var badLimit = await GetAsync($"/api/v1/orgs/{organizationId}/threads?limit=101", Alice);
        using var badCursor = await GetAsync($"/api/v1/orgs/{organizationId}/threads?after=nope", Alice);

        ThreadIds(first).Should().Equal(threads[2], threads[1]);
        ThreadIds(second).Should().Equal(threads[0]);
        second["next"].Should().BeNull();
        (await ErrorCodeAsync(badLimit)).Should().Be("messaging.page_invalid");
        (await ErrorCodeAsync(badCursor)).Should().Be("messaging.cursor_invalid");
    }

    [Fact]
    public async Task Quote_OfAReferenceRow_QuotesTheReplysCurrentTextAndShowsDeletedOnlyWhenTheReplyIsAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");
        using (await ReplyAsync(organizationId, channelId, rootId, Alice, "shared words", alsoSendToChannel: true))
        {
        }

        var rowId = await SingleIdAsync("SELECT id FROM messaging.messages WHERE kind = 'thread_broadcast' AND conversation_id = $1", channelId);

        using var quoting = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "about that", replyToMessageId = rowId });
        quoting.StatusCode.Should().Be(HttpStatusCode.Created);
        var quoteId = (await ReadJsonAsync(quoting))["id"]!.GetValue<Guid>();
        (await ReadJsonAsync(quoting))["replyTo"]!["text"]!.GetValue<string>().Should().Be("shared words");
        Publisher.Messages.Single(payload => payload.Message.Id == quoteId).Message.ReplyTo!.Text.Should().Be("shared words");

        using (await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{rowId}", Alice, new
        {
            blocks = JsonNode.Parse("""[{"type":"paragraph","children":[{"type":"text","text":"edited words"}]}]"""),
        }))
        {
        }

        var edited = (await ChannelItemAsync(organizationId, channelId, quoteId))["replyTo"]!;
        edited["text"]!.GetValue<string>().Should().Be("edited words");
        edited["deleted"]!.GetValue<bool>().Should().BeFalse();

        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{rowId}", Alice, null))
        {
        }

        var deleted = (await ChannelItemAsync(organizationId, channelId, quoteId))["replyTo"]!;
        deleted["deleted"]!.GetValue<bool>().Should().BeTrue();
        deleted["text"].Should().BeNull();
    }

    [Fact]
    public async Task ReactionAndPin_OnAReplyInAnArchivedParent_AreRefusedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");
        using var reply = await ReplyAsync(organizationId, channelId, rootId, Alice, "reply");
        var replyId = (await ReadJsonAsync(reply))["message"]!["id"]!.GetValue<Guid>();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        using var react = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{replyId}/reactions/{Uri.EscapeDataString("\U0001F389")}", Alice, null);
        using var pin = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{replyId}/pin", Alice, null);

        foreach (var response in new[] { react, pin })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_archived");
        }
    }

    [Fact]
    public async Task ThreadsList_Unread_LeavesOutThreadsWhoseNewerRepliesAreAllDeletedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        var rootId = await SendAsync(organizationId, channelId, "root");
        using var reply = await ReplyAsync(organizationId, channelId, rootId, Bob, "soon gone");
        var replyId = (await ReadJsonAsync(reply))["message"]!["id"]!.GetValue<Guid>();
        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads?unread=true", Alice))["items"]!.AsArray().Should().ContainSingle();

        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{replyId}", Bob, null))
        {
        }

        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads?unread=true", Alice))["items"]!.AsArray().Should().BeEmpty();
        var all = await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Alice);
        all["items"]![0]!["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(0);
    }

    [Fact]
    public async Task ManagementRoutes_OfAThread_AnswerNotFoundAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId);

        using var details = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}", Alice);
        using var members = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/members", Alice);
        using var join = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/join", Alice, new { });
        using var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/leave", Alice, new { });

        foreach (var response in new[] { details, members, join, leave })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_not_found");
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_members WHERE conversation_id = $1", threadId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Seen_OfAReply_AnswersLikeAnUnknownMessageAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");
        using var reply = await ReplyAsync(organizationId, channelId, rootId, Alice, "reply");
        var replyId = (await ReadJsonAsync(reply))["message"]!["id"]!.GetValue<Guid>();

        using var seen = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{replyId}/seen", Alice);

        seen.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(seen)).Should().Be("messaging.message_not_found");
    }

    [Theory]
    [InlineData(SystemRoles.Owner)]
    [InlineData(SystemRoles.Admin)]
    [Trait("Category", "Privacy")]
    public async Task Thread_OfAPrivateChannel_ForOwnerOrAdminOutsideIt_AnswersLikeUnknownEverywhereAsync(string role)
    {
        // Alice owns the organization. For the Owner case Bob (a Member) holds the channel and Alice is outside; for the Admin case Alice
        // holds it and Bob, an Admin, is outside.
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, role == SystemRoles.Owner ? SystemRoles.Member : SystemRoles.Admin);
        var (insider, outsider) = role == SystemRoles.Owner ? (Bob, Alice) : (Alice, Bob);
        var other = await AddSilentMemberAsync(organizationId);
        var channelId = await CreatePrivateChannelAsync(organizationId, insider, "Secret", other);
        var rootId = await SendAsync(organizationId, channelId, "between us", insider);
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId, insider, text: "private reply");
        var unknownConversation = Guid.CreateVersion7();

        using var reply = await ReplyAsync(organizationId, channelId, rootId, outsider, "let me in");
        using var unknownReply = await ReplyAsync(organizationId, unknownConversation, rootId, outsider, "let me in");
        using var read = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/messages", outsider);
        using var unknownRead = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{unknownConversation}/messages", outsider);
        using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", outsider, null);
        using var unknownFollow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{unknownConversation}/follow", outsider, null);
        using var readState = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{threadId}/read-state", outsider, new { epoch = s_epoch, lastReadSeq = 1, version = 0, mode = "auto" });
        using var unknownReadState = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{unknownConversation}/read-state", outsider, new { epoch = s_epoch, lastReadSeq = 1, version = 0, mode = "auto" });
        var listed = await GetAsync($"/api/v1/orgs/{organizationId}/threads", outsider);

        foreach (var (refused, unknown) in new[] { (reply, unknownReply), (read, unknownRead), (follow, unknownFollow), (readState, unknownReadState) })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(refused)).Should().Be("messaging.conversation_not_found");
            (await ProblemWithoutTraceAsync(refused)).Should().Be(await ProblemWithoutTraceAsync(unknown), "no oracle for the thread's existence");
        }

        var listedBody = await listed.Content.ReadAsStringAsync(CancellationToken);
        listedBody.Should().NotContain(threadId.ToString()).And.NotContain("private reply");
        listed.Dispose();
        var outsiderId = await AccountAsync(outsider);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.thread_followers WHERE account_id = $1 AND thread_id = $2", outsiderId, threadId)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.read_states WHERE account_id = $1 AND conversation_id = $2", outsiderId, threadId)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT reply_count FROM messaging.messages WHERE id = $1", rootId)).Should().Equal(1);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task ThreadsList_AfterLeavingThePrivateChannel_NoLongerShowsItsThreadAndNamesNoOtherFollowerAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var bob = await AccountAsync(Bob);
        var channelId = await CreatePrivateChannelAsync(organizationId, Alice, "Secret", bob);
        var rootId = await SendAsync(organizationId, channelId, "root");
        var threadId = await ThreadOfAsync(organizationId, channelId, rootId, Bob, text: "bob's reply");
        var beforeLeaving = await GetJsonAsync($"/api/v1/orgs/{organizationId}/threads", Bob);

        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        using var afterLeaving = await GetAsync($"/api/v1/orgs/{organizationId}/threads", Bob);
        using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{threadId}/follow", Bob, null);

        ThreadIds(beforeLeaving).Should().Equal(threadId);
        beforeLeaving.ToJsonString().Should().NotContain((await AccountAsync(Alice)).ToString(), "the list names no follower, not even the root's author");
        var body = await afterLeaving.Content.ReadAsStringAsync(CancellationToken);
        body.Should().NotContain(threadId.ToString()).And.NotContain(channelId.ToString());
        follow.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.thread_followers WHERE account_id = $1 AND thread_id = $2", bob, threadId))
            .Should().Equal(new object?[] { 1L }, "the row stays; reads filter by current access");
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task Reply_InAnotherOrganization_IsNotFoundAsync()
    {
        var (organizationId, _) = await ChannelAsync();
        var otherOrganization = await ProvisionForAsync(Bob);
        var otherChannel = await CreateChannelAsync(otherOrganization, Bob, "Elsewhere");
        var otherRoot = await SendAsync(otherOrganization, otherChannel, "not yours", Bob);
        var otherThread = await ThreadOfAsync(otherOrganization, otherChannel, otherRoot, Bob);

        using var reply = await ReplyAsync(organizationId, otherChannel, otherRoot, Alice, "x");
        using var read = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{otherThread}/messages", Alice);
        using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{otherThread}/follow", Alice, null);

        foreach (var response in new[] { reply, read, follow })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_not_found");
        }
    }

    [Fact]
    public async Task Logs_OfAReply_NeverCarryItsTextAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        var rootId = await SendAsync(organizationId, channelId, "root");

        using (await ReplyAsync(organizationId, channelId, rootId, Alice, "a very secret reply", alsoSendToChannel: true))
        {
        }

        Logs.Entries.Should().NotContain(entry => entry.Contains("very secret", StringComparison.Ordinal));
    }

    private async Task<(Guid OrganizationId, Guid ChannelId)> ChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        return (organizationId, await CreateChannelAsync(organizationId, Alice, "General"));
    }

    private async Task<Guid> SendAsync(Guid organizationId, Guid conversationId, string text, string author = Alice) =>
        (await SendMessageAsync(organizationId, conversationId, author, text))["id"]!.GetValue<Guid>();

    private Task<HttpResponseMessage> ReplyAsync(
        Guid organizationId, Guid conversationId, Guid rootId, string username, string text, Guid? clientMessageId = null, bool alsoSendToChannel = false) =>
        PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages/{rootId}/replies",
            username,
            new { clientMessageId = clientMessageId ?? Guid.NewGuid(), text, alsoSendToChannel });

    private Task<HttpResponseMessage> ReplyBlocksAsync(Guid organizationId, Guid conversationId, Guid rootId, string username, string blocks) =>
        PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages/{rootId}/replies",
            username,
            new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(blocks) });

    private async Task<Guid> ThreadOfAsync(
        Guid organizationId, Guid conversationId, Guid rootId, string username = Alice, string text = "reply", bool alsoSendToChannel = false)
    {
        using var response = await ReplyAsync(organizationId, conversationId, rootId, username, text, alsoSendToChannel: alsoSendToChannel);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await ReadJsonAsync(response))["threadId"]!.GetValue<Guid>();
    }

    private async Task<JsonNode> GetJsonAsync(string path, string username)
    {
        using var response = await GetAsync(path, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    private async Task<JsonNode> ChannelItemAsync(Guid organizationId, Guid channelId, Guid messageId) =>
        (await GetJsonAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Alice))["items"]!.AsArray()
            .Single(item => item!["id"]!.GetValue<Guid>() == messageId)!;

    private async Task<Guid> SingleIdAsync(string sql, Guid parameter) => (Guid)(await QuerySingleAsync(sql, parameter))[0]!;

    private async Task<IReadOnlyList<Guid>> QueryAsync(string sql, Guid parameter)
    {
        await using var connection = new Npgsql.NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
#pragma warning disable CA2100 // The SQL comes from the tests; values are parameters.
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        command.Parameters.Add(new Npgsql.NpgsqlParameter<Guid> { TypedValue = parameter });
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        var found = new List<Guid>();
        while (await reader.ReadAsync(CancellationToken))
        {
            found.Add(reader.GetGuid(0));
        }

        return found;
    }

    private static async Task<(string? Code, string? Reason)> ReasonAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        return (problem["code"]?.GetValue<string>(), problem["reason"]?.GetValue<string>());
    }

    private static async Task<string> ProblemWithoutTraceAsync(HttpResponseMessage response)
    {
        var problem = (await ReadJsonAsync(response)).AsObject();
        problem.Remove("traceId");
        return problem.ToJsonString();
    }

    private static IEnumerable<string?> Texts(JsonNode page) => page["items"]!.AsArray().Select(item => item!["text"]?.GetValue<string>());

    private static IEnumerable<Guid> ThreadIds(JsonNode page) => page["items"]!.AsArray().Select(item => item!["threadId"]!.GetValue<Guid>());
}
