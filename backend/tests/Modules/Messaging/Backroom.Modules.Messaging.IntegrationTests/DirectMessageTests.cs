using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Modules.Realtime.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// DMs and group DMs (docs/contracts/phase-2.md, flow 1 "DMs" and "Group DMs", "Server details (step 8)"): opening and reopening by the same
/// people in any order, the validation reasons, the hourly brake, two requests that race, leaving a group DM, the participants of the list and
/// the detail, and the conversion of a group DM into a private channel. Real tokens, real PostgreSQL and real row-level security.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class DirectMessageTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    protected override bool DirectMessagesEnabled => true;

    [Fact]
    public void PairKey_DoesNotDependOnTheOrderOrDuplicates_AndKeepsTheKindsApartAsync()
    {
        var (a, b, c) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

        PairKey.Of(ConversationKinds.GroupDm, [a, b, c]).Should().Be(PairKey.Of(ConversationKinds.GroupDm, [c, a, b, a]));
        PairKey.Of(ConversationKinds.GroupDm, [a, b, c]).Should().NotBe(PairKey.Of(ConversationKinds.GroupDm, [a, b]));
        PairKey.Of(ConversationKinds.Dm, [a, b]).Should().NotBe(PairKey.Of(ConversationKinds.GroupDm, [a, b]));
        PairKey.Of(ConversationKinds.Dm, [a, b]).Should().MatchRegex("^dm:[0-9a-f]{64}$", "a hash, never a list of people");
    }

    [Fact]
    public async Task Open_WithOneOtherMember_CreatesTheDmAndWritesIdOnlyEventsAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();

        using var response = await OpenAsync(organizationId, Alice, bob);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadJsonAsync(response);
        body["kind"]!.GetValue<string>().Should().Be("dm");
        body["name"].Should().BeNull();
        body["participantAccountIds"]!.AsArray().Select(id => id!.GetValue<Guid>()).Should().BeEquivalentTo([bob], "the other people, never the caller");
        body.AsObject().ContainsKey("readState").Should().BeFalse("the read state is behind its own flag");
        var id = body["id"]!.GetValue<Guid>();
        (await QuerySingleAsync(
            "SELECT kind, member_count, created_by, owner_account_id IS NULL, name IS NULL, pair_key IS NOT NULL, change_seq FROM messaging.conversations WHERE id = $1", id))
            .Should().Equal("dm", 2, alice, true, true, true, 0L);
        (await QuerySingleAsync(
            "SELECT count(*), count(*) FILTER (WHERE role = 'member' AND joined_seq = 0 AND added_by = account_id AND left_at IS NULL) FROM messaging.conversation_members WHERE conversation_id = $1", id))
            .Should().Equal(2L, 2L);

        var events = await OutboxAsync(organizationId);
        var created = events.Should().ContainSingle(entry => entry.Type == ConversationCreated.EventType).Subject.Payload.AsObject();
        created.Select(property => property.Key).Should().BeEquivalentTo(["event_id", "org_id", "occurred_at", "conversation_id", "kind", "created_by"]);
        created["kind"]!.GetValue<string>().Should().Be("dm");
        var added = events.Where(entry => entry.Type == ConversationMemberAdded.EventType).Select(entry => entry.Payload).ToArray();
        added.Select(payload => payload["account_id"]!.GetValue<Guid>()).Should().BeEquivalentTo([alice, bob]);
        added.Should().OnlyContain(payload => payload["actor_account_id"]!.GetValue<Guid>() == alice);
        Publisher.Memberships.Select(payload => (payload.AccountId, payload.Change)).Should().BeEquivalentTo(
            [(alice, MembershipChangedPayload.Added), (bob, MembershipChangedPayload.Added)], "each person's own account group");
        Publisher.Channels.Should().BeEmpty("a DM is never announced to the organization");
    }

    [Fact]
    public async Task Open_AgainByEitherPerson_ReturnsTheSameDmWithoutANewRowAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        var first = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob);
        var outbox = (await OutboxAsync(organizationId)).Count;

        var again = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.OK, bob);
        var reverse = await OpenedIdAsync(organizationId, Bob, HttpStatusCode.OK, alice);

        again.Should().Be(first);
        reverse.Should().Be(first);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1", organizationId)).Should().Equal(1L);
        (await OutboxAsync(organizationId)).Should().HaveCount(outbox, "reopening writes no event");
    }

    [Fact]
    public async Task Open_GroupInAnyOrder_OpensTheSameGroupAndListsTheOthersSortedAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var first = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);

        var reordered = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.OK, carol, bob, carol);
        var byBob = await OpenedIdAsync(organizationId, Bob, HttpStatusCode.OK, carol, alice);

        reordered.Should().Be(first);
        byBob.Should().Be(first);
        (await QuerySingleAsync("SELECT kind, member_count, pair_key LIKE 'group_dm:%' FROM messaging.conversations WHERE id = $1", first)).Should().Equal("group_dm", 3, true);
        using var response = await OpenAsync(organizationId, Alice, bob, carol);
        var participants = (await ReadJsonAsync(response))["participantAccountIds"]!.AsArray().Select(id => id!.GetValue<Guid>()).ToArray();
        participants.Should().BeEquivalentTo([bob, carol]).And.BeInAscendingOrder();
        var pair = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob);
        pair.Should().NotBe(first, "the same two people are a DM, not the group");
    }

    [Fact]
    public async Task Open_WithEightOthers_CreatesAGroupOfNineAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var others = new List<Guid> { bob };
        for (var index = 0; index < 7; index++)
        {
            others.Add(await AddSilentMemberAsync(organizationId));
        }

        using var response = await OpenAsync(organizationId, Alice, [.. others]);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadJsonAsync(response);
        body["kind"]!.GetValue<string>().Should().Be("group_dm");
        body["participantAccountIds"]!.AsArray().Should().HaveCount(8);
        (await QuerySingleAsync("SELECT member_count FROM messaging.conversations WHERE id = $1", body["id"]!.GetValue<Guid>())).Should().Equal(9);
    }

    [Theory]
    [InlineData("self", "self")]
    [InlineData("self-among-others", "self")]
    [InlineData("none", "count")]
    [InlineData("missing", "count")]
    [InlineData("nine", "count")]
    [InlineData("unknown", "member")]
    [InlineData("empty-id", "member")]
    [InlineData("deactivated", "member")]
    [InlineData("other-organization", "member")]
    public async Task Open_WithAnInvalidList_IsRefusedWithTheReasonAndStoresNothingAsync(string scenario, string reason)
    {
        var (organizationId, alice, bob) = await SetupAsync();
        var gone = await AddSilentMemberAsync(organizationId);
        await ExecuteAsync("UPDATE organization.members SET status = 'deactivated' WHERE org_id = $1 AND account_id = $2", organizationId, gone);
        var elsewhere = await ProvisionForAsync(Bob);
        var stranger = await AddSilentMemberAsync(elsewhere);
        var nine = new List<Guid>();
        for (var index = 0; index < 9 && scenario == "nine"; index++)
        {
            nine.Add(await AddSilentMemberAsync(organizationId));
        }

        object body = scenario switch
        {
            "self" => new { accountIds = new[] { alice } },
            "self-among-others" => new { accountIds = new[] { bob, alice } },
            "none" => new { accountIds = Array.Empty<Guid>() },
            "missing" => new { },
            "nine" => new { accountIds = nine },
            "unknown" => new { accountIds = new[] { Guid.CreateVersion7() } },
            "empty-id" => new { accountIds = new[] { Guid.Empty } },
            "deactivated" => new { accountIds = new[] { bob, gone } },
            _ => new { accountIds = new[] { stranger } },
        };

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var answer = await ReadJsonAsync(response);
        answer["code"]!.GetValue<string>().Should().Be("messaging.dm_invalid");
        answer["reason"]!.GetValue<string>().Should().Be(reason);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1", organizationId)).Should().Equal(0L);
        (await OutboxAsync(organizationId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Open_WhenTheCallerHasMadeThirtyInTheLastHour_IsRefusedButReopeningAndOthersAreNotAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        (await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob)).Should().NotBeEmpty();
        await SeedDirectRowsAsync(organizationId, alice, 29, TimeSpan.FromMinutes(1));

        using var refused = await OpenAsync(organizationId, Alice, carol);
        var reopened = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.OK, bob);
        var byBob = await OpenedIdAsync(organizationId, Bob, HttpStatusCode.Created, carol);

        refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(refused)).Should().Be("messaging.rate_limited");
        refused.Headers.RetryAfter.Should().NotBeNull();
        reopened.Should().NotBeEmpty("reopening is not counted");
        byBob.Should().NotBeEmpty("the brake is per account");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1 AND created_by = $2", organizationId, alice)).Should().Equal(30L);
    }

    [Fact]
    public async Task Open_WhenTheThirtyAreOlderThanAnHour_SucceedsAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        await SeedDirectRowsAsync(organizationId, alice, 30, TimeSpan.FromHours(2));

        (await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Open_ByTwoPeopleAtOnce_CreatesOneConversationAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        // Sign both in first: Keycloak refuses two first sign-ins of one user at the same moment.
        (await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Alice)).Dispose();
        (await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Bob)).Dispose();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(index =>
            index % 2 == 0 ? OpenAsync(organizationId, Alice, bob) : OpenAsync(organizationId, Bob, alice)));

        var statuses = responses.Select(response => response.StatusCode).ToArray();
        var ids = new List<Guid>();
        foreach (var response in responses)
        {
            ids.Add((await ReadJsonAsync(response))["id"]!.GetValue<Guid>());
            response.Dispose();
        }

        statuses.Count(status => status == HttpStatusCode.Created).Should().Be(1, "one request created it");
        statuses.Count(status => status == HttpStatusCode.OK).Should().Be(5, "the others found it");
        ids.Distinct().Should().ContainSingle();
        (await QuerySingleAsync("SELECT count(*), sum(member_count) FROM messaging.conversations WHERE org_id = $1", organizationId)).Should().Equal(1L, 2L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_members WHERE org_id = $1", organizationId)).Should().Equal(2L);
        (await OutboxAsync(organizationId)).Count(entry => entry.Type == ConversationCreated.EventType).Should().Be(1);
    }

    [Fact]
    public async Task Leave_ADm_IsRefusedAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var dm = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob);

        using var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{dm}/leave", Alice, new { });
        using var remove = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{dm}/members/{await AccountAsync(Alice)}", Alice, null);

        foreach (var response in new[] { leave, remove })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ErrorCodeAsync(response)).Should().Be("messaging.cannot_leave_dm");
        }

        (await QuerySingleAsync("SELECT member_count, pair_key IS NOT NULL FROM messaging.conversations WHERE id = $1", dm)).Should().Equal(2, true);
    }

    [Fact]
    public async Task Leave_AGroupDm_ClearsThePairKeySoTheSamePeopleOpenANewGroupAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        await SendMessageAsync(organizationId, group, Alice, "before the leave");
        var changeSeq = (long)(await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", group))[0]!;

        using var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { });

        leave.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT member_count, pair_key IS NULL, archived_at IS NULL, change_seq > $2 FROM messaging.conversations WHERE id = $1", group, changeSeq))
            .Should().Equal(2, true, true, true);
        (await OutboxAsync(organizationId)).Should().Contain(entry => entry.Type == ConversationMemberRemoved.EventType && entry.Payload["account_id"]!.GetValue<Guid>() == bob);
        var next = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        next.Should().NotBe(group, "the same people open a new group without the old messages");
        using var history = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{next}/messages", Alice);
        (await ReadJsonAsync(history))["items"]!.AsArray().Should().BeEmpty();
        using var asLeaver = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/messages", Bob);
        asLeaver.StatusCode.Should().Be(HttpStatusCode.NotFound, "read access ends with the leave");
        using var remaining = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{group}", Alice);
        (await ReadJsonAsync(remaining))["participantAccountIds"]!.AsArray().Select(id => id!.GetValue<Guid>()).Should().Equal(carol);
    }

    [Fact]
    public async Task Leave_AGroupDmByItsLastMembers_ArchivesItAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        await ExecuteAsync("UPDATE messaging.conversation_members SET left_at = now() WHERE conversation_id = $1 AND account_id = $2", group, carol);
        await ExecuteAsync("UPDATE messaging.conversations SET member_count = 2 WHERE id = $1", group);

        using var first = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Alice, new { });
        using var second = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { });

        first.StatusCode.Should().Be(HttpStatusCode.NoContent);
        second.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await QuerySingleAsync("SELECT member_count, pair_key IS NULL, archived_at IS NOT NULL FROM messaging.conversations WHERE id = $1", group)).Should().Equal(0, true, true);
        (await OutboxAsync(organizationId)).Should().ContainSingle(entry => entry.Type == ConversationChanged.EventType && entry.Payload["change"]!.GetValue<string>() == "archived");
    }

    [Fact]
    public async Task Members_OfAGroupDm_CannotBeAddedOrRemovedAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var dave = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);

        using var add = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/members", Alice, new { accountIds = new[] { dave } });
        using var remove = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{group}/members/{bob}", Alice, null);
        using var transfer = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{group}/owner", Alice, new { accountId = bob });

        add.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(add)).Should().Be("messaging.group_dm_add_creates_new");
        remove.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(remove)).Should().Be("messaging.not_a_private_channel");
        transfer.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await QuerySingleAsync("SELECT member_count, pair_key IS NOT NULL FROM messaging.conversations WHERE id = $1", group)).Should().Equal(3, true);
    }

    [Fact]
    public async Task Messages_InADm_AreSentAndReadByBothPeopleAndNoOneElseAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var dm = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob);

        var sent = await SendMessageAsync(organizationId, dm, Alice, "hello bob");
        await SendMessageAsync(organizationId, dm, Bob, "hello alice");
        using var history = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{dm}/messages", Bob);

        sent["seq"]!.GetValue<long>().Should().Be(1);
        (await ReadJsonAsync(history))["items"]!.AsArray().Select(item => item!["text"]!.GetValue<string>()).Should().BeEquivalentTo(["hello bob", "hello alice"]);
    }

    [Fact]
    public async Task List_ShowsTheOtherPeopleOfEachDmAndGroupAndNoneForChannelsAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var channel = await CreateChannelAsync(organizationId, Alice, "General");
        var dm = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);

        using var asAlice = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Alice);
        using var asBob = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Bob);
        using var detail = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{group}", Bob);

        var aliceItems = (await ReadJsonAsync(asAlice))["items"]!.AsArray().ToDictionary(item => item!["id"]!.GetValue<Guid>(), item => item!);
        aliceItems.Keys.Should().BeEquivalentTo([channel, dm, group]);
        Ids(aliceItems[dm]).Should().Equal(bob);
        Ids(aliceItems[group]).Should().BeEquivalentTo([bob, carol]);
        aliceItems[channel].AsObject().ContainsKey("participantAccountIds").Should().BeFalse();
        aliceItems[dm]["name"].Should().BeNull("names are never stored; clients resolve them");
        var bobItems = (await ReadJsonAsync(asBob))["items"]!.AsArray().ToDictionary(item => item!["id"]!.GetValue<Guid>(), item => item!);
        bobItems.Keys.Should().BeEquivalentTo([dm, group], "Bob is not in the channel");
        Ids(bobItems[dm]).Should().Equal(alice);
        Ids(bobItems[group]).Should().BeEquivalentTo([alice, carol]);
        var body = await ReadJsonAsync(detail);
        Ids(body).Should().BeEquivalentTo([alice, carol]);
        body["kind"]!.GetValue<string>().Should().Be("group_dm");
        body["memberCount"]!.GetValue<int>().Should().Be(3);
        using var channelDetail = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channel}", Alice);
        (await ReadJsonAsync(channelDetail)).AsObject().ContainsKey("participantAccountIds").Should().BeFalse();
    }

    [Fact]
    public async Task List_OfArchivedConversations_AlsoCarriesTheParticipantsAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        await ExecuteAsync("UPDATE messaging.conversations SET archived_at = now() WHERE id = $1", group);

        using var archived = await GetAsync($"/api/v1/orgs/{organizationId}/conversations?archived=true", Alice);
        using var open = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Alice);

        var items = (await ReadJsonAsync(archived))["items"]!.AsArray();
        items.Should().ContainSingle();
        Ids(items[0]!).Should().BeEquivalentTo([bob, carol]);
        (await ReadJsonAsync(open))["items"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Convert_AGroupDm_BecomesAPrivateChannelOwnedByTheConverterAndKeepsHistoryAndMembersAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        await SendMessageAsync(organizationId, group, Alice, "planning starts here");
        var before = (long)(await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", group))[0]!;
        var updates = Publisher.Conversations.Count;

        using var response = await ConvertGroupAsync(organizationId, group, Bob, "  Project Nine  ");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(response);
        body["kind"]!.GetValue<string>().Should().Be("private_channel");
        body["name"]!.GetValue<string>().Should().Be("Project Nine");
        body["ownerAccountId"]!.GetValue<Guid>().Should().Be(bob);
        body["role"]!.GetValue<string>().Should().Be("owner");
        body["memberCount"]!.GetValue<int>().Should().Be(3);
        body.AsObject().ContainsKey("participantAccountIds").Should().BeFalse("it is a channel now");
        (await QuerySingleAsync(
            "SELECT kind, name, name_key, owner_account_id, pair_key IS NULL, member_count, change_seq FROM messaging.conversations WHERE id = $1", group))
            .Should().Equal("private_channel", "Project Nine", "project nine", bob, true, 3, before + 1);
        (await QuerySingleAsync(
            "SELECT count(*) FILTER (WHERE role = 'owner' AND account_id = $2), count(*) FILTER (WHERE role = 'member'), count(*) FILTER (WHERE left_at IS NULL) FROM messaging.conversation_members WHERE conversation_id = $1", group, bob))
            .Should().Equal(1L, 2L, 3L);
        using var history = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/messages", Alice);
        (await ReadJsonAsync(history))["items"]!.AsArray().Select(item => item!["text"]!.GetValue<string>()).Should().Equal("planning starts here");

        var changed = (await OutboxAsync(organizationId)).Should().ContainSingle(entry => entry.Type == ConversationChanged.EventType).Subject.Payload.AsObject();
        changed.Select(property => property.Key).Should().BeEquivalentTo(["event_id", "org_id", "occurred_at", "conversation_id", "kind", "change", "actor_account_id", "member_count"]);
        changed["change"]!.GetValue<string>().Should().Be("converted");
        changed["kind"]!.GetValue<string>().Should().Be("private_channel");
        changed["member_count"]!.GetValue<int>().Should().Be(3);
        changed["actor_account_id"]!.GetValue<Guid>().Should().Be(bob);
        Publisher.Conversations.Skip(updates).Should().ContainSingle().Which.Should().BeEquivalentTo(
            new ConversationUpdatedPayload(organizationId, group, "Project Nine", null, null, 3, before + 1, TestCellEpoch.Initial.ToString(System.Globalization.CultureInfo.InvariantCulture), "private_channel"));

        // It is a private channel now: Alice may add people, Bob (the owner) renames it, and the admins' count sees one.
        var dave = await AddSilentMemberAsync(organizationId);
        using var add = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/members", Alice, new { accountIds = new[] { dave } });
        using var rename = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/conversations/{group}", Bob, new { name = "Project Ten" });
        using var count = await GetAsync($"/api/v1/orgs/{organizationId}/private-channels/count", Alice);
        add.StatusCode.Should().Be(HttpStatusCode.NoContent);
        rename.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(count))["count"]!.GetValue<int>().Should().Be(1);

        // The people can open a new group again: the pair key went with the conversion.
        (await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol)).Should().NotBe(group);
    }

    [Fact]
    public async Task Convert_WithAnExistingChannelName_SucceedsAndTakesNoChannelBrakeAsync()
    {
        var (organizationId, alice, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        await CreateChannelAsync(organizationId, Alice, "General");
        await SeedChannelRowsAsync(organizationId, alice, 19);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);

        using var response = await ConvertGroupAsync(organizationId, group, Alice, "General");

        response.StatusCode.Should().Be(HttpStatusCode.OK, "private names are never compared");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1 AND name_key = 'general'", organizationId)).Should().Equal(2L);
    }

    [Fact]
    public async Task Convert_WhenRefused_ChangesNothingAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        var dm = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob);
        var channel = await CreateChannelAsync(organizationId, Alice, "General");
        var privateChannel = await CreatePrivateChannelAsync(organizationId, Bob, "Secret", await AccountAsync(Alice));
        var stored = async (Guid id) => await QuerySingleAsync("SELECT kind, name, change_seq, owner_account_id, pair_key, archived_at FROM messaging.conversations WHERE id = $1", id);
        var snapshots = new[] { await stored(group), await stored(dm), await stored(channel), await stored(privateChannel) };

        using var ofDm = await ConvertGroupAsync(organizationId, dm, Alice, "Nope");
        using var ofChannel = await ConvertGroupAsync(organizationId, channel, Alice, "Nope");
        using var ofPrivate = await ConvertGroupAsync(organizationId, privateChannel, Alice, "Nope");
        using var unknown = await ConvertGroupAsync(organizationId, Guid.CreateVersion7(), Alice, "Nope");
        using var emptyName = await ConvertGroupAsync(organizationId, group, Alice, "   ");
        using var missingName = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/convert-to-private-channel", Alice, new { });
        using var controlName = await ConvertGroupAsync(organizationId, group, Alice, "bad\u0007name");
        using var longName = await ConvertGroupAsync(organizationId, group, Alice, new string('a', 81));

        foreach (var response in new[] { ofDm, ofChannel, ofPrivate })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ErrorCodeAsync(response)).Should().Be("messaging.not_a_group_dm");
        }

        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(unknown)).Should().Be("messaging.conversation_not_found");
        foreach (var response in new[] { emptyName, missingName, controlName, longName })
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ErrorCodeAsync(response)).Should().Be("messaging.channel_name_invalid");
        }

        var after = new[] { await stored(group), await stored(dm), await stored(channel), await stored(privateChannel) };
        after.Should().BeEquivalentTo(snapshots);
        (await OutboxAsync(organizationId)).Should().NotContain(entry => entry.Type == ConversationChanged.EventType);
    }

    [Fact]
    public async Task Convert_WithoutThePermissionToCreatePrivateChannels_IsForbiddenAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, role: null);
        var alice = await AccountAsync(Alice);
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Bob, HttpStatusCode.Created, alice, carol);

        using var response = await ConvertGroupAsync(organizationId, group, Bob, "Mine");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response)).Should().Be("permissions.forbidden");
        (await QuerySingleAsync("SELECT kind FROM messaging.conversations WHERE id = $1", group)).Should().Equal("group_dm");
    }

    [Fact]
    public async Task Convert_Repeated_AnswersTheSameDetailForTheOwnerAndChangesNothingAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        using var first = await ConvertGroupAsync(organizationId, group, Alice, "Project");
        var seq = await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", group);
        var updates = Publisher.Conversations.Count;

        using var repeat = await ConvertGroupAsync(organizationId, group, Alice, "Another name");
        using var byMember = await ConvertGroupAsync(organizationId, group, Bob, "Project");

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        repeat.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(repeat);
        body["kind"]!.GetValue<string>().Should().Be("private_channel");
        body["name"]!.GetValue<string>().Should().Be("Project", "the repeat renames nothing");
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", group)).Should().Equal(seq);
        Publisher.Conversations.Should().HaveCount(updates);
        byMember.StatusCode.Should().Be(HttpStatusCode.Conflict, "only the owner's repeat is answered");
    }

    [Fact]
    public async Task Open_WhenTheKeyIsHeldByAGroupTheCallerIsNotInAnyMore_NeverFailsWithAServerErrorAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        // The state a leave that commits between the lookup and the read would have shown, with the key left behind.
        await ExecuteAsync("UPDATE messaging.conversation_members SET left_at = now() WHERE conversation_id = $1 AND account_id = $2", group, await AccountAsync(Alice));

        using var response = await OpenAsync(organizationId, Alice, bob, carol);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("messaging.dm_busy");
    }

    [Fact]
    public async Task Convert_WhenArchivedOrWithoutAConfirmedEpoch_IsRefusedAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        CellEpoch.Epoch = null;

        using var unconfirmed = await ConvertGroupAsync(organizationId, group, Alice, "Mine");
        CellEpoch.Epoch = TestCellEpoch.Initial;
        await ExecuteAsync("UPDATE messaging.conversations SET archived_at = now() WHERE id = $1", group);
        using var archived = await ConvertGroupAsync(organizationId, group, Alice, "Mine");

        unconfirmed.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorCodeAsync(unconfirmed)).Should().Be("cell.epoch_unconfirmed");
        archived.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(archived)).Should().Be("messaging.conversation_archived");
        (await QuerySingleAsync("SELECT kind FROM messaging.conversations WHERE id = $1", group)).Should().Equal("group_dm");
    }

    [Fact]
    public async Task Convert_ByAPersonWhoLeftTheGroup_IsNotFoundAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { })).EnsureSuccessStatusCode();

        using var response = await ConvertGroupAsync(organizationId, group, Bob, "Mine");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_not_found");
    }

    [Fact]
    public async Task OpenAndConvert_LogOnlyIdsAsync()
    {
        var (organizationId, _, bob) = await SetupAsync();
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await OpenedIdAsync(organizationId, Alice, HttpStatusCode.Created, bob, carol);
        using (var converted = await ConvertGroupAsync(organizationId, group, Alice, "Hidden Roadmap"))
        {
            converted.EnsureSuccessStatusCode();
        }


        Logs.Entries.Should().NotContain(entry => entry.Contains("Hidden Roadmap", StringComparison.Ordinal));
        Logs.Entries.Should().Contain(entry => entry.Contains("opened in organization", StringComparison.Ordinal) && entry.Contains(group.ToString(), StringComparison.Ordinal));
    }

    private async Task<(Guid OrganizationId, Guid Alice, Guid Bob)> SetupAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        return (organizationId, await AccountAsync(Alice), await AccountAsync(Bob));
    }

    private Task<HttpResponseMessage> OpenAsync(Guid organizationId, string username, params Guid[] others) =>
        PostAsync($"/api/v1/orgs/{organizationId}/dms", username, new { accountIds = others });

    private async Task<Guid> OpenedIdAsync(Guid organizationId, string username, HttpStatusCode expected, params Guid[] others)
    {
        using var response = await OpenAsync(organizationId, username, others);
        response.StatusCode.Should().Be(expected);
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }

    private Task<HttpResponseMessage> ConvertGroupAsync(Guid organizationId, Guid conversationId, string username, string name) =>
        PostAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/convert-to-private-channel", username, new { name });

    private static Guid[] Ids(JsonNode item) => [.. item["participantAccountIds"]!.AsArray().Select(id => id!.GetValue<Guid>())];

    // Rows of DMs the account created, as if made through the API, for the brake.
    private Task SeedDirectRowsAsync(Guid organizationId, Guid creator, int count, TimeSpan age) => ExecuteAsync(
        """
        INSERT INTO messaging.conversations (id, org_id, kind, pair_key, created_by, created_at)
        SELECT gen_random_uuid(), $1, 'dm', 'dm:seed' || i, $2, now() - $4::interval - make_interval(secs => i)
        FROM generate_series(1, $3) AS i
        """,
        organizationId, creator, count, age);

    private Task SeedChannelRowsAsync(Guid organizationId, Guid creator, int count) => ExecuteAsync(
        """
        INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at)
        SELECT gen_random_uuid(), $1, 'private_channel', 'seed' || i, 'seed' || i, $2, now() - make_interval(secs => i)
        FROM generate_series(1, $3) AS i
        """,
        organizationId, creator, count);
}
