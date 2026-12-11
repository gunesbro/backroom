using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The plan's history boundary in Messaging's read paths and writes (docs/contracts/phase-2.md, flow 12 and "Server details (step 20, history boundary)"):
/// messages older than the organization's visible history appear in no read and cannot be the target of a write, the boundary marker comes with every
/// message read, unread counts start at it, and lifting the limit shows everything again. Privacy rule: hidden content never leaves the server.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class HistoryBoundaryTests(PostgresDatabase database, KeycloakRealm keycloak) : HistoryBoundaryTestBase(database, keycloak)
{
    private static readonly string[] s_lunch = ["Pizza", "Sushi"];
    private static readonly int[] s_first = [1];

    private sealed record Setup(Guid OrganizationId, Guid ChannelId, Guid Old1, Guid Old2, Guid New1, Guid New2);

    // Two messages older than the window and two inside it, all by Alice in a channel both are in; the limit is set last.
    private async Task<Setup> ChannelWithHiddenHistoryAsync(Func<Guid, Guid, Guid, Task>? beforeAging = null)
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var old1 = await SendIdAsync(organizationId, channelId, Alice, "old one");
        var old2 = await SendIdAsync(organizationId, channelId, Alice, "old two");
        var new1 = await SendIdAsync(organizationId, channelId, Alice, "new one");
        var new2 = await SendIdAsync(organizationId, channelId, Alice, "new two");
        if (beforeAging is not null)
        {
            await beforeAging(organizationId, channelId, old1);
        }

        await AgeAsync(old1);
        await AgeAsync(old2);
        Limits.Set(organizationId, Days);
        return new Setup(organizationId, channelId, old1, old2, new1, new2);
    }

    [Fact]
    public async Task ListMessages_WhenTheLimitHidesOlderMessages_ReturnsTheVisibleOnesAndTheBoundaryAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();

        var page = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob);

        Ids(page).Should().Equal(setup.New2, setup.New1);
        page["next"].Should().BeNull();
        page["historyBoundaryReached"]!.GetValue<bool>().Should().BeTrue();
        var boundary = page["historyBoundary"]!;
        boundary["reason"]!.GetValue<string>().Should().Be("plan");
        boundary["visibleFromSeq"]!.GetValue<long>().Should().Be(page["items"]!.AsArray()[1]!["seq"]!.GetValue<long>());
        boundary["visibleFrom"]!.GetValue<DateTimeOffset>().Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(-Days), TimeSpan.FromMinutes(1));
        page.ToJsonString().Should().NotContain("old one").And.NotContain("old two");
    }

    [Fact]
    public async Task ListMessages_WithACursorBelowTheBoundary_StartsOrStopsThereWithoutResyncAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();

        var forward = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob, $"?after=0&epoch={Epoch}");
        var backward = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob, $"?before=2&epoch={Epoch}");
        var paged = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob, $"?limit=1");

        Ids(forward).Should().Equal(setup.New1, setup.New2);
        forward["historyBoundaryReached"]!.GetValue<bool>().Should().BeTrue();
        Ids(backward).Should().BeEmpty();
        backward["historyBoundaryReached"]!.GetValue<bool>().Should().BeTrue();
        Ids(paged).Should().Equal(setup.New2);
        paged["next"].Should().NotBeNull("one more visible message follows");
        paged["historyBoundaryReached"].Should().BeNull("the page did not reach the boundary");
    }

    [Fact]
    public async Task ListMessages_ChangedAfter_LeavesOutChangesToHiddenMessagesAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        await EditAsync(setup.ChannelId, setup.Old1, "edited while hidden");
        await DeleteAsync(setup.ChannelId, setup.Old2);

        var page = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob, $"?changed_after=0&epoch={Epoch}");

        Ids(page).Should().Equal(setup.New1, setup.New2);
        page["historyBoundary"].Should().NotBeNull();
        page.ToJsonString().Should().NotContain("edited while hidden");
    }

    [Fact]
    public async Task ListMessages_WhenTheLimitIsLifted_ShowsEveryMessageAgainWithoutAMarkerAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        Ids(await PageAsync(setup.OrganizationId, setup.ChannelId, Bob)).Should().HaveCount(2);

        Limits.Set(setup.OrganizationId, null);
        var page = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob);

        Ids(page).Should().Equal(setup.New2, setup.New1, setup.Old2, setup.Old1);
        page["historyBoundary"].Should().BeNull();
        page["historyBoundaryReached"].Should().BeNull();
    }

    [Fact]
    public async Task ListMessages_WhenTheLimitIsLowered_HidesMoreAtOnceAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        await AgeAsync(setup.New1, TimeSpan.FromDays(10));
        Limits.Set(setup.OrganizationId, 30);
        Ids(await PageAsync(setup.OrganizationId, setup.ChannelId, Bob)).Should().Equal(setup.New2, setup.New1);

        Limits.Set(setup.OrganizationId, 7);

        Ids(await PageAsync(setup.OrganizationId, setup.ChannelId, Bob)).Should().Equal(setup.New2);
    }

    [Fact]
    public async Task Around_AHiddenAnchor_AnswersLikeAnUnknownMessageAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();

        using var hidden = await GetAsync($"/api/v1/orgs/{setup.OrganizationId}/conversations/{setup.ChannelId}/messages?around={setup.Old2}", Bob);
        using var unknown = await GetAsync($"/api/v1/orgs/{setup.OrganizationId}/conversations/{setup.ChannelId}/messages?around={Guid.CreateVersion7()}", Bob);

        await ShouldBeNotFoundAsync(hidden, "messaging.message_not_found");
        (await ProblemAsync(hidden)).Should().Be(await ProblemAsync(unknown));
    }

    [Fact]
    public async Task Around_AVisibleAnchor_StopsTheOlderSideAtTheBoundaryAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();

        var page = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob, $"?around={setup.New1}");

        Ids(page).Should().Equal(setup.New2, setup.New1);
        page["before"].Should().BeNull();
        page["historyBoundary"]!["visibleFromSeq"]!.GetValue<long>().Should().Be(page["anchor"]!["seq"]!.GetValue<long>());
    }

    [Fact]
    public async Task Writes_ToAHiddenMessage_AnswerLikeAnUnknownMessageAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        var org = setup.OrganizationId;
        var unknown = Guid.CreateVersion7();

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Patch, "/api/v1/orgs/{0}/messages/{1}", new { blocks = JsonNode.Parse(Paragraph("rewritten")) }),
            (HttpMethod.Delete, "/api/v1/orgs/{0}/messages/{1}", null),
            (HttpMethod.Put, "/api/v1/orgs/{0}/messages/{1}/reactions/" + ThumbsUp, null),
            (HttpMethod.Delete, "/api/v1/orgs/{0}/messages/{1}/reactions/" + ThumbsUp, null),
            (HttpMethod.Put, "/api/v1/orgs/{0}/messages/{1}/pin", null),
            (HttpMethod.Delete, "/api/v1/orgs/{0}/messages/{1}/pin", null),
            (HttpMethod.Put, "/api/v1/orgs/{0}/saved/{1}", null),
            (HttpMethod.Get, "/api/v1/orgs/{0}/messages/{1}/seen", null),
            (HttpMethod.Post, "/api/v1/orgs/{0}/messages/{1}/forward", new { targets = new[] { new { conversationId = setup.ChannelId } }, clientRequestId = Guid.NewGuid() }),
        })
        {
            using var hidden = await SendAsync(method, string.Format(System.Globalization.CultureInfo.InvariantCulture, path, org, setup.Old1), Alice, body);
            using var missing = await SendAsync(method, string.Format(System.Globalization.CultureInfo.InvariantCulture, path, org, unknown), Alice, body);
            await ShouldBeNotFoundAsync(hidden, "messaging.message_not_found");
            (await ProblemAsync(hidden)).Should().Be(await ProblemAsync(missing), $"{method} {path} must not tell a hidden message from an unknown one");
        }

        // The hidden message is untouched.
        var stored = await QuerySingleAsync("SELECT text, deleted_at FROM messaging.messages WHERE id = $1", setup.Old1);
        stored[0].Should().Be("old one");
        stored[1].Should().Be(DBNull.Value);
    }

    [Fact]
    public async Task Reply_ToAHiddenMessage_AnswersLikeAReplyToAnUnknownOneAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        var path = $"/api/v1/orgs/{setup.OrganizationId}/conversations/{setup.ChannelId}/messages";

        using var quote = await PostAsync(path, Bob, new { clientMessageId = Guid.NewGuid(), text = "re", replyToMessageId = setup.Old1 });
        using var quoteUnknown = await PostAsync(path, Bob, new { clientMessageId = Guid.NewGuid(), text = "re", replyToMessageId = Guid.CreateVersion7() });
        using var thread = await PostAsync($"{path}/{setup.Old1}/replies", Bob, new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(Paragraph("re")) });
        using var threadUnknown = await PostAsync($"{path}/{Guid.CreateVersion7()}/replies", Bob, new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(Paragraph("re")) });

        quote.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ProblemAsync(quote)).Should().Be(await ProblemAsync(quoteUnknown));
        await ShouldBeNotFoundAsync(thread, "messaging.message_not_found");
        (await ProblemAsync(thread)).Should().Be(await ProblemAsync(threadUnknown));
    }

    [Fact]
    public async Task Reply_QuotingAMessageThePlanHides_ShowsTheQuoteAsDeletedAsync()
    {
        Guid reply = Guid.Empty;
        var setup = await ChannelWithHiddenHistoryAsync(async (organizationId, channelId, old1) =>
            reply = (await SendBlocksAsync(organizationId, channelId, Bob, Paragraph("answer"), replyTo: old1))["id"]!.GetValue<Guid>());

        var page = await PageAsync(setup.OrganizationId, setup.ChannelId, Bob);

        var quote = page["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == reply)!["replyTo"]!;
        quote["messageId"]!.GetValue<Guid>().Should().Be(setup.Old1);
        quote["deleted"]!.GetValue<bool>().Should().BeTrue();
        quote["text"].Should().BeNull();
        quote["authorAccountId"].Should().BeNull();
        page.ToJsonString().Should().NotContain("old one");
    }

    [Fact]
    public async Task ForwardedCopy_OfAHiddenOriginal_ShowsThePlaceholderWithoutContentAsync()
    {
        Guid other = Guid.Empty;
        var setup = await ChannelWithHiddenHistoryAsync(async (organizationId, _, old1) =>
        {
            other = await CreateChannelAsync(organizationId, Alice, "Other");
            using var forwarded = await PostAsync(
                $"/api/v1/orgs/{organizationId}/messages/{old1}/forward", Alice, new { targets = new[] { new { conversationId = other } }, clientRequestId = Guid.NewGuid() });
            forwarded.StatusCode.Should().Be(HttpStatusCode.Created);
        });

        var page = await PageAsync(setup.OrganizationId, other, Alice);

        var forward = page["items"]!.AsArray().Single()!["forward"]!;
        forward["hidden"]!.GetValue<bool>().Should().BeTrue();
        forward["deleted"]!.GetValue<bool>().Should().BeFalse();
        forward["text"].Should().BeNull();
        forward["blocks"].Should().BeNull();
        forward["authorAccountId"].Should().BeNull();
        forward["originalMessageId"].Should().BeNull();
        page.ToJsonString().Should().NotContain("old one");
    }

    [Fact]
    public async Task Pins_OfHiddenMessages_AreLeftOutOfThePinsListAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync(async (organizationId, _, old1) =>
        {
            using var pin = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/messages/{old1}/pin", Alice, null);
            pin.StatusCode.Should().Be(HttpStatusCode.NoContent);
        });
        using (var pinNew = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{setup.OrganizationId}/messages/{setup.New1}/pin", Alice, null))
        {
            pinNew.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var response = await GetAsync($"/api/v1/orgs/{setup.OrganizationId}/conversations/{setup.ChannelId}/pins", Bob);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        Ids(await ReadJsonAsync(response)).Should().Equal(setup.New1);
    }

    [Fact]
    public async Task Polls_ThePlanHides_AnswerLikeAnUnknownPollAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        using var created = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/polls", Alice, new { clientMessageId = Guid.NewGuid(), question = "Lunch?", options = s_lunch });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var poll = (await ReadJsonAsync(created))["message"]!["id"]!.GetValue<Guid>();
        await AgeAsync(poll);
        Limits.Set(organizationId, Days);

        using var read = await GetAsync($"/api/v1/orgs/{organizationId}/polls/{poll}", Bob);
        using var vote = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/polls/{poll}/vote", Bob, new { optionIds = s_first });
        using var unvote = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/polls/{poll}/vote", Bob, null);
        using var voters = await GetAsync($"/api/v1/orgs/{organizationId}/polls/{poll}/options/1/voters", Bob);
        using var unknown = await GetAsync($"/api/v1/orgs/{organizationId}/polls/{Guid.CreateVersion7()}", Bob);

        using var unknownVoters = await GetAsync($"/api/v1/orgs/{organizationId}/polls/{Guid.CreateVersion7()}/options/1/voters", Bob);
        await ShouldBeNotFoundAsync(read, "messaging.poll_not_found");
        await ShouldBeNotFoundAsync(vote, "messaging.poll_not_found");
        await ShouldBeNotFoundAsync(unvote, "messaging.poll_not_found");
        (await ProblemAsync(read)).Should().Be(await ProblemAsync(unknown));
        (await ProblemAsync(voters)).Should().Be(await ProblemAsync(unknownVoters));
        voters.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task UnreadCounts_StartAtTheBoundary_InTheListAndInSyncAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();

        var entry = await ConversationInListAsync(setup.OrganizationId, setup.ChannelId, Bob);
        var snapshot = await OkAsync(SnapshotAsync(setup.OrganizationId, Bob));
        var delta = await OkAsync(SyncAsync(setup.OrganizationId, Bob));

        entry["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(2);
        var snapshotEntry = snapshot["conversations"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == setup.ChannelId)!;
        snapshotEntry["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(2);
        snapshotEntry["historyBoundary"]!["reason"]!.GetValue<string>().Should().Be("plan");
        var deltaEntry = delta["conversations"]!.AsArray().Single(item => item!["conversationId"]!.GetValue<Guid>() == setup.ChannelId)!;
        deltaEntry["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(2);
        deltaEntry["historyBoundary"]!["visibleFromSeq"]!.GetValue<long>().Should().Be(snapshotEntry["historyBoundary"]!["visibleFromSeq"]!.GetValue<long>());
    }

    [Fact]
    public async Task OpenMentions_InHiddenMessages_AreLeftOutOfTheSnapshotAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var hidden = (await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("old", bob)))["id"]!.GetValue<Guid>();
        var visible = (await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("new", bob)))["id"]!.GetValue<Guid>();
        await AgeAsync(hidden);
        Limits.Set(organizationId, Days);

        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob));

        snapshot["openMentions"]!.AsArray().Select(item => item!["messageId"]!.GetValue<Guid>()).Should().Equal(visible);
    }

    [Fact]
    public async Task ConversationList_WhenEveryMessageIsHidden_ShowsNoPreviewAndSortsByCreationAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var only = await SendIdAsync(organizationId, channelId, Alice, "long ago");
        await AgeAsync(only);
        await ExecuteAsync("UPDATE messaging.conversations SET last_message_at = now() - interval '30 days', created_at = now() - interval '60 minutes' WHERE id = $1", channelId);
        // A conversation whose newest (visible) message is older than the hidden one's creation: by creation the hidden one sorts above it.
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{other}/join", Bob, new { }))
        {
        }

        await SendIdAsync(organizationId, other, Alice, "recent");
        await ExecuteAsync("UPDATE messaging.conversations SET last_message_at = now() - interval '90 minutes' WHERE id = $1", other);
        Limits.Set(organizationId, Days);

        var entry = await ConversationInListAsync(organizationId, channelId, Bob);
        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations?limit=100", Bob);
        var order = Ids(await ReadJsonAsync(list));
        Array.IndexOf(order, channelId).Should().BeLessThan(Array.IndexOf(order, other), "the conversation sorts by its creation, not by its hidden newest message");

        entry["preview"].Should().BeNull();
        entry["noVisibleMessages"]!.GetValue<bool>().Should().BeTrue("the conversation has messages, all hidden by the plan");
        (await ConversationInListAsync(organizationId, other, Bob))["noVisibleMessages"].Should().BeNull();
        entry["lastMessageAt"].Should().BeNull();
        entry["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(0);
        entry.ToJsonString().Should().NotContain("long ago");
    }

    [Fact]
    public async Task ConversationList_WhenOlderMessagesAreHidden_PreviewsTheNewestVisibleOneAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();

        var entry = await ConversationInListAsync(setup.OrganizationId, setup.ChannelId, Bob);

        entry["preview"]!["messageId"]!.GetValue<Guid>().Should().Be(setup.New2);
        entry["lastMessageAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task MessagePreviews_ForNotifications_LeaveOutHiddenMessagesAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        var bob = await AccountAsync(Bob);
        IReadOnlyDictionary<Guid, string>? previews = null;

        await InOrganizationAsync(setup.OrganizationId, async services =>
            previews = await services.GetRequiredService<IMessagePreviews>().ReadAsync(setup.OrganizationId, bob, [setup.Old1, setup.New1], 100, CancellationToken));

        previews!.Keys.Should().Equal(setup.New1);
    }

    [Fact]
    public async Task MessagePreviewPage_NamesHiddenMessages_DeletedOnesIncluded_SoTheBellLeavesThemOutAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        await DeleteAsync(setup.ChannelId, setup.Old2);
        var bob = await AccountAsync(Bob);
        MessagePreviewPage? page = null;

        await InOrganizationAsync(setup.OrganizationId, async services =>
            page = await services.GetRequiredService<IMessagePreviews>().ReadPageAsync(setup.OrganizationId, bob, [setup.Old1, setup.Old2, setup.New1], 100, CancellationToken));

        page!.Texts.Keys.Should().Equal(setup.New1);
        page.Hidden.Should().BeEquivalentTo([setup.Old1, setup.Old2]);
    }

    [Fact]
    public async Task PersonalDataSource_IgnoresThePlan_AndReturnsTheAuthorsHiddenMessagesAsync()
    {
        var setup = await ChannelWithHiddenHistoryAsync();
        var alice = await AccountAsync(Alice);
        IReadOnlyList<PersonalMessage>? own = null;

        await InOrganizationAsync(setup.OrganizationId, async services =>
            own = await services.GetRequiredService<IPersonalDataSource>().ListOwnMessagesAsync(alice, Guid.Empty, 100, CancellationToken));

        own!.Select(message => message.MessageId).Should().Equal(setup.Old1, setup.Old2, setup.New1, setup.New2);
        own!.Select(message => message.Text).Should().Contain("old one");
    }
}
