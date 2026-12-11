using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The plan's history boundary in threads, followed threads, the saved list and reminders, the activity feed in sync and the pins answer
/// (docs/contracts/phase-2.md, flow 12 and "Server details (step 20, history boundary)"). Privacy rule: nothing below the boundary leaves the server.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class HistoryBoundaryMoreTests(PostgresDatabase database, KeycloakRealm keycloak) : HistoryBoundaryTestBase(database, keycloak)
{
    private async Task<(Guid ThreadId, Guid[] Replies)> ThreadAsync(Guid organizationId, Guid channelId, Guid rootId, int replies)
    {
        var ids = new Guid[replies];
        Guid threadId = Guid.Empty;
        for (var i = 0; i < replies; i++)
        {
            var reply = await ReplyInThreadAsync(organizationId, channelId, rootId, Alice, Paragraph($"reply {i}"));
            threadId = reply["threadId"]!.GetValue<Guid>();
            ids[i] = reply["message"]!["id"]!.GetValue<Guid>();
        }

        return (threadId, ids);
    }

    private async Task<JsonNode> FollowedAsync(Guid organizationId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/threads", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    [Fact]
    public async Task FollowedThreads_UnderALimit_MarkAHiddenRootCountFromTheThreadsBoundaryAndLeaveOutFullyHiddenThreadsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = await SendIdAsync(organizationId, channelId, Alice, "old root");
        var (thread, replies) = await ThreadAsync(organizationId, channelId, root, 3);
        var otherRoot = await SendIdAsync(organizationId, channelId, Alice, "other root");
        var (oldThread, oldReplies) = await ThreadAsync(organizationId, channelId, otherRoot, 1);
        foreach (var followed in new[] { thread, oldThread })
        {
            using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{followed}/follow", Bob, null);
            follow.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // The first root and its first two replies, and the whole second thread, are older than the window; the last reply is not.
        foreach (var id in new[] { root, replies[0], replies[1], otherRoot, oldReplies[0] })
        {
            await AgeAsync(id);
        }

        await ExecuteAsync("UPDATE messaging.conversations SET last_message_at = now() - interval '30 days' WHERE id = $1", oldThread);
        Limits.Set(organizationId, Days);

        var page = await FollowedAsync(organizationId, Bob);
        var threadPage = await PageAsync(organizationId, thread, Bob);

        var item = page["items"]!.AsArray().Should().ContainSingle("a thread whose every reply is hidden is left out").Subject!;
        item["threadId"]!.GetValue<Guid>().Should().Be(thread);
        item["rootHidden"]!.GetValue<bool>().Should().BeTrue();
        item["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(1, "only the visible reply counts");
        Ids(threadPage).Should().Equal(replies[2]);
        threadPage["historyBoundary"]!["reason"]!.GetValue<string>().Should().Be("plan");
        threadPage.ToJsonString().Should().NotContain("reply 0").And.NotContain("reply 1");

        Limits.Set(organizationId, null);
        var unlimited = (await FollowedAsync(organizationId, Bob))["items"]!.AsArray();
        unlimited.Should().HaveCount(2);
        unlimited.Should().OnlyContain(entry => entry!["rootHidden"] == null);
    }

    [Fact]
    public async Task SavedList_AndReminders_LeaveOutMessagesThePlanHidesAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var old = await SendIdAsync(organizationId, channelId, Alice, "old saved");
        var recent = await SendIdAsync(organizationId, channelId, Alice, "new saved");
        var remindAt = DateTimeOffset.UtcNow.AddDays(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        foreach (var id in new[] { old, recent })
        {
            using var saved = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/saved/{id}", Bob, new { remindAt });
            saved.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await AgeAsync(old);
        Limits.Set(organizationId, Days);

        var savedPage = await PageOfAsync($"/api/v1/orgs/{organizationId}/saved", Bob);
        var remindersPage = await PageOfAsync($"/api/v1/orgs/{organizationId}/saved?tab=reminders", Bob);

        SavedIds(savedPage).Should().Equal(recent);
        SavedIds(remindersPage).Should().Equal(recent);
        savedPage.ToJsonString().Should().NotContain("old saved");
    }

    [Fact]
    public async Task ReminderDue_OnAMessageThePlanHides_IsDroppedSilentlyAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var old = await SendIdAsync(organizationId, channelId, Alice, "old");
        var remindAt = DateTimeOffset.UtcNow.AddMinutes(5).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        using (var saved = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/saved/{old}", Bob, new { remindAt }))
        {
            saved.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The job's claim: reminded_at set to the claim time, which the event carries.
        await ExecuteAsync("UPDATE messaging.saved_items SET reminded_at = remind_at WHERE message_id = $1", old);
        var claimed = (DateTime)(await QuerySingleAsync("SELECT reminded_at FROM messaging.saved_items WHERE message_id = $1", old))[0]!;
        await AgeAsync(old);
        Limits.Set(organizationId, Days);

        var delivered = await DeliverAsync<ReminderDue, ReminderDueFeedHandler>(
            new ReminderDue(Guid.CreateVersion7(), organizationId, new DateTimeOffset(DateTime.SpecifyKind(claimed, DateTimeKind.Utc)), bob, old));

        delivered.Should().BeTrue();
        (await FeedAsync(organizationId, bob)).Should().NotContain(row => row.Kind == ActivityKinds.ReminderDue);
        (await ActivityEventsAsync(organizationId)).Should().NotContain(entry => entry["kind"]!.GetValue<string>() == ActivityKinds.ReminderDue);
        var row = await QuerySingleAsync("SELECT remind_at, reminded_at FROM messaging.saved_items WHERE message_id = $1", old);
        row.Should().Equal([DBNull.Value, DBNull.Value], "the reminder is dropped; the entry stays saved");
    }

    [Fact]
    public async Task SyncDelta_LeavesOutFeedRowsThatPointIntoHiddenHistoryAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var old = (await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("old", bob)))["id"]!.GetValue<Guid>();
        var recent = (await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("new", bob)))["id"]!.GetValue<Guid>();
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        await AgeAsync(old);
        Limits.Set(organizationId, Days);

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        page["activity"]!.AsArray().Select(row => row!["messageId"]!.GetValue<Guid>()).Should().Equal(recent);
    }

    [Fact]
    public async Task Pins_UnderALimit_CarryTheBoundaryAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var old = await SendIdAsync(organizationId, channelId, Alice, "old");
        await SendIdAsync(organizationId, channelId, Alice, "new");
        await AgeAsync(old);
        Limits.Set(organizationId, Days);

        var pins = await PageOfAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/pins", Bob);

        pins["historyBoundary"]!["reason"]!.GetValue<string>().Should().Be("plan");
        pins["items"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task FollowedThreads_UnreadOnly_LeaveOutThreadsWhoseOnlyUnreadRepliesAreHidden_InTheListAndTheSnapshotAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = await SendIdAsync(organizationId, channelId, Alice, "root");
        var (phantom, replies) = await ThreadAsync(organizationId, channelId, root, 2);
        var otherRoot = await SendIdAsync(organizationId, channelId, Alice, "other root");
        var (hiddenRootThread, otherReplies) = await ThreadAsync(organizationId, channelId, otherRoot, 1);
        var fullyHiddenRoot = await SendIdAsync(organizationId, channelId, Alice, "third root");
        var (fullyHidden, hiddenReplies) = await ThreadAsync(organizationId, channelId, fullyHiddenRoot, 1);
        foreach (var followed in new[] { phantom, hiddenRootThread, fullyHidden })
        {
            using var follow = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/threads/{followed}/follow", Bob, null);
            follow.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // phantom: its only unread visible reply is deleted, the other unread one hidden. hiddenRootThread: the root is hidden, the reply is not.
        // fullyHidden: every reply is hidden.
        await AgeAsync(replies[0]);
        await DeleteAsync(phantom, replies[1]);
        foreach (var id in new[] { root, otherRoot })
        {
            await AgeAsync(id);
        }

        await AgeAsync(hiddenReplies[0]);
        await ExecuteAsync("UPDATE messaging.conversations SET last_message_at = now() - interval '30 days' WHERE id = $1", fullyHidden);
        Limits.Set(organizationId, Days);

        using var unread = await GetAsync($"/api/v1/orgs/{organizationId}/threads?unread=true", Bob);
        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob));

        var listed = (await ReadJsonAsync(unread))["items"]!.AsArray();
        listed.Select(item => item!["threadId"]!.GetValue<Guid>()).Should().Equal(hiddenRootThread);
        var inSnapshot = snapshot["followedThreads"]!.AsArray().Should().ContainSingle().Subject!;
        inSnapshot["threadId"]!.GetValue<Guid>().Should().Be(hiddenRootThread);
        inSnapshot["rootHidden"]!.GetValue<bool>().Should().BeTrue();
        inSnapshot["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(1);
        otherReplies.Should().ContainSingle();
    }

    [Fact]
    public async Task SyncDelta_LeavesOutAFeedRowOfAThreadReplyThePlanHidesAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = await SendIdAsync(organizationId, channelId, Alice, "root");
        var bobReply = await ReplyInThreadAsync(organizationId, channelId, root, Bob, Paragraph("bob"));
        var old = await ReplyInThreadAsync(organizationId, channelId, root, Alice, Paragraph("old reply"));
        var recent = await ReplyInThreadAsync(organizationId, channelId, root, Alice, Paragraph("new reply"));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        await AgeAsync(bobReply["message"]!["id"]!.GetValue<Guid>());
        await AgeAsync(old["message"]!["id"]!.GetValue<Guid>());
        Limits.Set(organizationId, Days);

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        var messageIds = page["activity"]!.AsArray().Select(row => row!["messageId"]!.GetValue<Guid>()).ToArray();
        messageIds.Should().Contain(recent["message"]!["id"]!.GetValue<Guid>(), "the visible reply's row is delivered");
        messageIds.Should().NotContain(old["message"]!["id"]!.GetValue<Guid>(), "the hidden reply's row is left out");
    }

    private async Task<JsonNode> PageOfAsync(string path, string username)
    {
        using var response = await GetAsync(path, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
        return await ReadJsonAsync(response);
    }

    private static Guid[] SavedIds(JsonNode page) => [.. page["items"]!.AsArray().Select(item => item!["message"]!["id"]!.GetValue<Guid>())];

    [Fact]
    public async Task AllDms_UnderALimit_MarkOnlyADmWhoseMessagesAreAllHiddenAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var hiddenDm = await OpenDmAsync(organizationId, Alice, bob);
        await AgeAsync(await SendIdAsync(organizationId, hiddenDm, Alice, "long ago"));
        await ExecuteAsync("UPDATE messaging.conversations SET last_message_at = now() - interval '30 days' WHERE id = $1", hiddenDm);
        var empty = await OpenDmAsync(organizationId, Bob, await AddSilentMemberAsync(organizationId));

        var unlimited = await DirectEntriesAsync(organizationId);
        unlimited[hiddenDm]["noVisibleMessages"].Should().BeNull("without a limit nothing is hidden");

        Limits.Set(organizationId, Days);
        var entries = await DirectEntriesAsync(organizationId);

        entries[hiddenDm]["noVisibleMessages"]!.GetValue<bool>().Should().BeTrue();
        entries[hiddenDm]["lastMessageAt"].Should().BeNull();
        entries[hiddenDm]["preview"].Should().BeNull();
        entries[empty]["noVisibleMessages"].Should().BeNull("a DM without messages is not one whose messages are hidden");
        entries[empty]["lastMessageAt"].Should().BeNull();
        (await ConversationInListAsync(organizationId, hiddenDm, Bob))["noVisibleMessages"]!.GetValue<bool>().Should().BeTrue();
    }

    private async Task<Guid> OpenDmAsync(Guid organizationId, string username, params Guid[] accountIds)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", username, new { accountIds });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }

    private async Task<Dictionary<Guid, JsonNode>> DirectEntriesAsync(Guid organizationId)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations?kind=direct&limit=100", Bob);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadJsonAsync(response))["items"]!.AsArray().ToDictionary(item => item!["id"]!.GetValue<Guid>(), item => item!);
    }
}
