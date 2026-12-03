using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Application.Persistence;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>GET .../sync/snapshot?after=&amp;limit=</c> (docs/contracts/phase-2.md, "Server details (step 14)"): the person's conversations in the list's
/// item shape, the followed threads and open mentions of the first page, and the cursor the state is consistent with.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SyncSnapshotTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    private readonly IsolationRecorder _isolation = new();

    protected override void ConfigureCellServices(IServiceCollection services)
    {
        services.AddSingleton(_isolation);
        services.AddScoped<ISyncStore>(provider => new RecordingSyncStore(
            new SyncStore(provider.GetRequiredService<DatabaseSession>()), provider.GetRequiredService<DatabaseSession>(), provider.GetRequiredService<IsolationRecorder>()));
    }

    [Fact]
    public async Task Routes_TheSnapshotRunsInRepeatableReadAndTheDeltaInTheDefaultAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        (await OkAsync(SnapshotAsync(organizationId, Bob))).Should().NotBeNull();
        _isolation.Levels.Should().NotBeEmpty().And.OnlyContain(level => level == "repeatable read", "the snapshot route must begin its unit of work in REPEATABLE READ");
        _isolation.Levels.Clear();

        (await OkAsync(SyncAsync(organizationId, Bob))).Should().NotBeNull();
        _isolation.Levels.Should().NotBeEmpty().And.OnlyContain(level => level == "read committed");
    }
    [Fact]
    public async Task Snapshot_FirstPage_HasTheConversationsFollowedThreadsOpenMentionsAndTheFeedCursorAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var mention = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("look", bob));
        var root = await SendMessageAsync(organizationId, channelId, Alice, "root");
        var rootId = root["id"]!.GetValue<Guid>();
        var threadId = (await ReplyInThreadAsync(organizationId, channelId, rootId, Bob, MentionBlocks("mine")))["threadId"]!.GetValue<Guid>();
        await ReplyInThreadAsync(organizationId, channelId, rootId, Alice, MentionBlocks("theirs"));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        var position = await FeedPositionAsync(organizationId, bob);
        position.Should().BeGreaterThan(0);

        var page = await OkAsync(SnapshotAsync(organizationId, Bob));

        page["epoch"]!.GetValue<string>().Should().Be(Epoch);
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf(position));
        page["next"].Should().BeNull();
        var conversation = page["conversations"]!.AsArray().Should().ContainSingle().Subject!;
        (conversation["id"]!.GetValue<Guid>(), conversation["kind"]!.GetValue<string>(), conversation["name"]!.GetValue<string>(), conversation["archived"]!.GetValue<bool>())
            .Should().Be((channelId, "public_channel", "General", false));
        conversation["createdAt"].Should().NotBeNull();
        conversation["changeSeq"]!.GetValue<long>().Should().BeGreaterThan(0);
        conversation["lastMessageSeq"]!.GetValue<long>().Should().BeGreaterThan(0);
        conversation["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(2, "the mention and the root, not Bob's own reply and not the thread's replies");
        conversation["readState"]!["seenSeq"]!.GetValue<long>().Should().Be(0);
        var thread = page["followedThreads"]!.AsArray().Should().ContainSingle().Subject!;
        (thread["threadId"]!.GetValue<Guid>(), thread["conversationId"]!.GetValue<Guid>(), thread["rootMessageId"]!.GetValue<Guid>(), thread["replyCount"]!.GetValue<int>())
            .Should().Be((threadId, channelId, rootId, 2));
        thread["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(1, "Alice's reply; Bob's own does not count");
        var open = page["openMentions"]!.AsArray();
        open.Select(node => node!["messageId"]!.GetValue<Guid>()).Should().Contain(mention["id"]!.GetValue<Guid>());
        var openMention = open.Single(node => node!["messageId"]!.GetValue<Guid>() == mention["id"]!.GetValue<Guid>())!;
        (openMention["conversationId"]!.GetValue<Guid>(), openMention["seq"]!.GetValue<long>()).Should().Be((channelId, mention["seq"]!.GetValue<long>()));
        alice.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Snapshot_PagesByConversationIdAndSendsThreadsAndMentionsWithTheFirstPageOnlyAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var channels = new List<Guid> { channelId };
        for (var index = 0; index < 2; index++)
        {
            var extra = await CreateChannelAsync(organizationId, Alice, $"extra{index}");
            using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{extra}/join", Bob, new { }))
            {
            }

            channels.Add(extra);
        }

        await SeedFeedAsync(organizationId, bob, 4);

        var first = await OkAsync(SnapshotAsync(organizationId, Bob, "?limit=2"));
        var token = first["next"]!.GetValue<string>();
        token.Length.Should().BeLessThanOrEqualTo(128);
        var second = await OkAsync(SnapshotAsync(organizationId, Bob, $"?limit=2&after={token}"));

        first["followedThreads"].Should().NotBeNull();
        first["openMentions"].Should().NotBeNull();
        second["followedThreads"].Should().BeNull();
        second["openMentions"].Should().BeNull();
        second["next"].Should().BeNull();
        second["cursor"]!.GetValue<string>().Should().Be(first["cursor"]!.GetValue<string>()).And.Be(CursorOf(4));
        var ids = ConversationIds(first).Concat(ConversationIds(second)).ToList();
        ids.Should().BeEquivalentTo(channels).And.BeInAscendingOrder();
    }

    [Fact]
    public async Task Snapshot_ADirectMessage_CarriesTheOtherParticipantsLikeTheListAsync()
    {
        var (organizationId, _, alice, _) = await ChannelWithBobAsync();
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { await AccountAsync(Bob) } });
        opened.EnsureSuccessStatusCode();
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();

        var item = (await OkAsync(SnapshotAsync(organizationId, Bob)))["conversations"]!.AsArray().Single(node => node!["id"]!.GetValue<Guid>() == dm)!;

        item["kind"]!.GetValue<string>().Should().Be("dm");
        item["participantAccountIds"]!.AsArray().Select(node => node!.GetValue<Guid>()).Should().Equal(alice);
    }

    [Fact]
    public async Task Snapshot_AChangeCommittedAfterThePageWasRead_IsDeliveredByTheDeltaFromItsCursorAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("before", bob));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob, "?limit=1"));
        var cursor = snapshot["cursor"]!.GetValue<string>();

        var later = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("after", bob, alice));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        var delta = await OkAsync(SyncAsync(organizationId, Bob, $"?since={cursor}"));

        var row = delta["activity"]!.AsArray().Should().ContainSingle().Subject!;
        row["messageId"]!.GetValue<Guid>().Should().Be(later["id"]!.GetValue<Guid>());
        FeedSeqs(delta).Should().Equal(2);
        delta["cursor"]!.GetValue<string>().Should().Be(CursorOf(2));
    }

    [Fact]
    public async Task Snapshot_OpenMentions_AreThoseAfterTheReadPositionNewestFirstAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var first = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("one", bob));
        var second = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("two", bob));
        var third = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("three", bob));
        using (var read = await PutExplicitReadAsync(organizationId, channelId, Bob, first["seq"]!.GetValue<long>()))
        {
            read.EnsureSuccessStatusCode();
        }

        var open = (await OkAsync(SnapshotAsync(organizationId, Bob)))["openMentions"]!.AsArray();

        open.Select(node => node!["messageId"]!.GetValue<Guid>()).Should().Equal(third["id"]!.GetValue<Guid>(), second["id"]!.GetValue<Guid>());
    }

    [Fact]
    public async Task Snapshot_ADeletedMessage_IsNoLongerAnOpenMentionAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var sent = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("oops", bob));
        using (var delete = await RequestAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{sent["id"]!.GetValue<Guid>()}", Alice))
        {
            delete.EnsureSuccessStatusCode();
        }

        (await OkAsync(SnapshotAsync(organizationId, Bob)))["openMentions"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Snapshot_AnArchivedConversation_IsListedWithTheFlagAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        var item = (await OkAsync(SnapshotAsync(organizationId, Bob)))["conversations"]![0]!;

        item["archived"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Snapshot_ATokenOfAnotherEpochOrAnotherKind_IsRefusedAsSpecifiedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var otherEpoch = SyncTokens.Encode(new SnapshotToken(TestCellEpoch.Initial + 1, 0, Guid.Empty));
        var good = SyncTokens.Encode(new SnapshotToken(TestCellEpoch.Initial, 0, Guid.Empty));

        using var stale = await SnapshotAsync(organizationId, Bob, $"?after={otherEpoch}");
        using var garbage = await SnapshotAsync(organizationId, Bob, "?after=!!!");
        using var overlong = await SnapshotAsync(organizationId, Bob, $"?after={new string('A', 129)}");
        using var accepted = await SnapshotAsync(organizationId, Bob, $"?after={good}");

        stale.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(stale)).Should().Be("messaging.resync_required");
        garbage.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(garbage)).Should().Be("messaging.cursor_invalid");
        overlong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        ConversationIds(await ReadJsonAsync(accepted)).Should().Equal(channelId);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("501")]
    public async Task Snapshot_ALimitOutsideOneToFiveHundred_IsRefusedAsync(string limit)
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        using var response = await SnapshotAsync(organizationId, Bob, $"?limit={limit}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("limit");
    }

    [Fact]
    public async Task Snapshot_WithoutAConfirmedEpoch_AnswersServiceUnavailableAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        CellEpoch.Epoch = null;

        using var response = await SnapshotAsync(organizationId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task UnitOfWork_WithTheRepeatableReadRequest_BeginsInThatIsolationLevelAndOtherwiseInTheDefaultAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        (await IsolationAsync(organizationId, repeatableRead: true)).Should().Be("repeatable read");
        (await IsolationAsync(organizationId, repeatableRead: false)).Should().Be("read committed");
    }

    private async Task<string?> IsolationAsync(Guid organizationId, bool repeatableRead)
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<OrganizationContext>().Enter(organizationId);
        scope.ServiceProvider.GetRequiredService<UnitOfWorkIsolation>().RepeatableRead = repeatableRead;
        var session = scope.ServiceProvider.GetRequiredService<DatabaseSession>();
        await session.BeginAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SHOW transaction_isolation", session.Connection, session.Transaction);
        var level = (string?)await command.ExecuteScalarAsync(CancellationToken);
        await session.CommitAsync(CancellationToken);
        return level;
    }
}
