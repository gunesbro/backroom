using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>GET .../sync?since=&amp;limit=</c> (docs/contracts/phase-2.md, "Server details (step 14)"): the feed phase, the conversation phase, the cursor
/// and its refusals.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SyncDeltaTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    [Fact]
    public async Task Delta_WithoutSince_ReturnsTheFeedTheCompactStateAndACursorAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var sent = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hello", bob, alice));
        var second = await SendMessageAsync(organizationId, channelId, Alice, "second");
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        page["epoch"]!.GetValue<string>().Should().Be(Epoch);
        var row = page["activity"]!.AsArray().Should().ContainSingle().Subject!;
        (row["feedSeq"]!.GetValue<long>(), row["kind"]!.GetValue<string>(), row["conversationId"]!.GetValue<Guid>(), row["messageId"]!.GetValue<Guid>(), row["actorAccountId"]!.GetValue<Guid>())
            .Should().Be((1L, ActivityKinds.Mention, channelId, sent["id"]!.GetValue<Guid>(), alice));
        var conversation = page["conversations"]!.AsArray().Should().ContainSingle().Subject!;
        conversation["conversationId"]!.GetValue<Guid>().Should().Be(channelId);
        conversation["kind"]!.GetValue<string>().Should().Be("public_channel");
        conversation["lastMessageSeq"]!.GetValue<long>().Should().Be(second["seq"]!.GetValue<long>());
        conversation["changeSeq"]!.GetValue<long>().Should().BeGreaterThanOrEqualTo(second["seq"]!.GetValue<long>());
        conversation["archived"]!.GetValue<bool>().Should().BeFalse();
        var readState = conversation["readState"]!;
        (readState["lastReadSeq"]!.GetValue<long>(), readState["version"]!.GetValue<long>(), readState["seenSeq"]!.GetValue<long>(), readState["unreadCount"]!.GetValue<int>())
            .Should().Be((0L, 0L, 0L, 2));
        page["next"].Should().BeNull();
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf(1));
        page["pending"]!.GetValue<bool>().Should().BeFalse();
        page["degraded"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Delta_FromTheReturnedCursor_ReturnsNothingNewAndTheSameCursorAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hello", bob, alice));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        var cursor = (await OkAsync(SyncAsync(organizationId, Bob)))["cursor"]!.GetValue<string>();

        var again = await OkAsync(SyncAsync(organizationId, Bob, $"?since={cursor}"));

        again["activity"]!.AsArray().Should().BeEmpty();
        again["cursor"]!.GetValue<string>().Should().Be(cursor);
        ConversationIds(again).Should().Equal([channelId], "the compact state is complete on every sync");
    }

    [Fact]
    public async Task Delta_WalkAcrossBothPhases_PagesInOrderAndHandsOutTheCursorOnTheLastPageOnlyAsync()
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

        await SeedFeedAsync(organizationId, bob, 5);

        var seqs = new List<long>();
        var conversationIds = new List<Guid>();
        var cursors = new List<string?>();
        string? since = null;
        var pages = 0;
        do
        {
            var page = await OkAsync(SyncAsync(organizationId, Bob, since is null ? "?limit=2" : $"?limit=2&since={since}"));
            seqs.AddRange(FeedSeqs(page));
            conversationIds.AddRange(ConversationIds(page));
            cursors.Add(page["cursor"]?.GetValue<string>());
            since = page["next"]?.GetValue<string>();
            (since is null).Should().Be(page["cursor"] is not null, "the cursor comes with the last page only");
            since?.Length.Should().BeLessThanOrEqualTo(128);
            pages++;
        }
        while (since is not null && pages < 20);

        seqs.Should().Equal(1, 2, 3, 4, 5);
        conversationIds.Should().BeEquivalentTo(channels).And.OnlyHaveUniqueItems();
        cursors.Take(cursors.Count - 1).Should().OnlyContain(cursor => cursor == null);
        cursors[^1].Should().Be(CursorOf(5));
        pages.Should().Be(4, "the feed takes pages of 2, 2 and 1 (the last also starts the conversations), then one more page holds the last conversation");
    }

    [Fact]
    public async Task Delta_ARowThatArrivesDuringTheConversationPhase_ComesWithTheNextSyncAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        for (var index = 0; index < 2; index++)
        {
            var extra = await CreateChannelAsync(organizationId, Alice, $"extra{index}");
            using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{extra}/join", Bob, new { }))
            {
            }
        }

        await SeedFeedAsync(organizationId, bob, 2);
        var first = await OkAsync(SyncAsync(organizationId, Bob, "?limit=2"));
        first["next"].Should().NotBeNull("three conversations need a second page");
        await SeedFeedAsync(organizationId, bob, 1);

        var last = await OkAsync(SyncAsync(organizationId, Bob, $"?limit=2&since={first["next"]!.GetValue<string>()}"));

        last["activity"]!.AsArray().Should().BeEmpty("the feed phase is over");
        last["cursor"]!.GetValue<string>().Should().Be(CursorOf(2));
        var next = await OkAsync(SyncAsync(organizationId, Bob, $"?since={last["cursor"]!.GetValue<string>()}"));
        FeedSeqs(next).Should().Equal(3);
        channelId.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Delta_ASmallPage_OfAFeedWithRowsOfOtherPeople_ReturnsOnlyTheirOwnRowsAsync()
    {
        var (organizationId, _, alice, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, alice, 3);
        await SeedFeedAsync(organizationId, bob, 1);

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        FeedSeqs(page).Should().Equal(1);
        page["cursor"]!.GetValue<string>().Should().Be(CursorOf(1));
    }

    [Fact]
    public async Task Delta_AConversationTheCallerLeft_IsMissingFromTheCompactStateAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "other");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{other}/join", Bob, new { }))
        {
        }

        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        ConversationIds(await OkAsync(SyncAsync(organizationId, Bob))).Should().Equal(other);
    }

    [Fact]
    public async Task Delta_AnArchivedConversation_StaysInTheCompactStateWithTheFlagAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        var page = await OkAsync(SyncAsync(organizationId, Bob));

        var conversation = page["conversations"]!.AsArray().Should().ContainSingle().Subject!;
        conversation["conversationId"]!.GetValue<Guid>().Should().Be(channelId);
        conversation["archived"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Delta_AfterAnExplicitRead_CarriesTheNewReadStateAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var one = await SendMessageAsync(organizationId, channelId, Alice, "one");
        await SendMessageAsync(organizationId, channelId, Alice, "two");
        var position = one["seq"]!.GetValue<long>();
        using (var read = await PutExplicitReadAsync(organizationId, channelId, Bob, position))
        {
            read.EnsureSuccessStatusCode();
        }

        var readState = (await OkAsync(SyncAsync(organizationId, Bob)))["conversations"]![0]!["readState"]!;

        (readState["lastReadSeq"]!.GetValue<long>(), readState["version"]!.GetValue<long>(), readState["unreadCount"]!.GetValue<int>()).Should().Be((position, 1L, 1));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("501")]
    public async Task Delta_ALimitOutsideOneToFiveHundred_IsRefusedAsync(string limit)
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        using var response = await SyncAsync(organizationId, Bob, $"?limit={limit}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await ReadJsonAsync(response);
        body["code"]!.GetValue<string>().Should().Be("messaging.sync_invalid");
        body["reason"]!.GetValue<string>().Should().Be("limit");
    }

    [Fact]
    public async Task Delta_WithoutAConfirmedEpoch_AnswersServiceUnavailableWithRetryAfterAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        CellEpoch.Epoch = null;

        using var response = await SyncAsync(organizationId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorCodeAsync(response)).Should().Be("cell.epoch_unconfirmed");
        response.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task Delta_AnOutsiderOrAnAnonymousCaller_GetsNothingAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        var elsewhere = await ProvisionForAsync(Bob);

        using var outsider = await SyncAsync(organizationId, null);
        using var other = await SyncAsync(elsewhere, Alice);

        outsider.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delta_ThePageNeverCarriesMessageContentOrNamesAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("SECRETMARKER", bob));
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        using var response = await SyncAsync(organizationId, Bob);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);

        body.Should().NotContain("SECRETMARKER").And.NotContain("General");
        Logs.Entries.Should().NotContain(entry => entry.Contains("SECRETMARKER", StringComparison.Ordinal) || entry.Contains("General", StringComparison.Ordinal));
    }

    // Cursor refusals (docs/contracts/phase-2.md, "Server details (step 14)").

    [Theory]
    [InlineData("!!not-base64!!")]
    [InlineData("AAAA")]
    public async Task Delta_AMalformedSince_AsksForAFullResyncAsync(string since)
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        await AssertResyncAsync(organizationId, since);
    }

    [Fact]
    public async Task Delta_AnOverlongSince_AsksForAFullResyncAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        await AssertResyncAsync(organizationId, new string('A', 129));
        await AssertResyncAsync(organizationId, SyncTokens.EncodeCursor(TestCellEpoch.Initial, 0) + new string('A', 60));
    }

    [Fact]
    public async Task Delta_ACursorOfAnotherEpoch_AsksForAFullResyncAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        await AssertResyncAsync(organizationId, CursorOf(0, TestCellEpoch.Initial + 1));
    }

    [Fact]
    public async Task Delta_ACursorAheadOfTheServer_AsksForAFullResyncAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();

        await AssertResyncAsync(organizationId, CursorOf(1));
        await SeedFeedAsync(organizationId, bob, 3);
        await AssertResyncAsync(organizationId, CursorOf(4));
        using var current = await SyncAsync(organizationId, Bob, $"?since={CursorOf(3)}");
        current.StatusCode.Should().Be(HttpStatusCode.OK, "the position the feed has reached is not ahead");
    }

    [Fact]
    public async Task Delta_ACursorOlderThanTheStoredFeed_AsksForAFullResyncAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, bob, 5);
        await ExecuteAsync("DELETE FROM messaging.activity WHERE org_id = $1 AND account_id = $2 AND seq <= 2", organizationId, bob);

        await AssertResyncAsync(organizationId, CursorOf(0));
        await AssertResyncAsync(organizationId, null);
        await AssertResyncAsync(organizationId, CursorOf(1));
        using var edge = await SyncAsync(organizationId, Bob, $"?since={CursorOf(2)}");
        edge.StatusCode.Should().Be(HttpStatusCode.OK, "rows 3 to 5 are all still there");

        await ExecuteAsync("DELETE FROM messaging.activity WHERE org_id = $1 AND account_id = $2", organizationId, bob);
        await AssertResyncAsync(organizationId, CursorOf(2));
        using var caughtUp = await SyncAsync(organizationId, Bob, $"?since={CursorOf(5)}");
        caughtUp.StatusCode.Should().Be(HttpStatusCode.OK, "a person who had everything needs nothing that was deleted");
    }

    [Fact]
    public async Task Delta_ARowMissingFromTheMiddleOrTheStartOfTheNextPage_AsksForAFullResyncAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, bob, 5);
        await ExecuteAsync("DELETE FROM messaging.activity WHERE org_id = $1 AND account_id = $2 AND seq = 3", organizationId, bob);

        await AssertResyncAsync(organizationId, CursorOf(0));
        await AssertResyncAsync(organizationId, CursorOf(2));
        using var after = await SyncAsync(organizationId, Bob, $"?since={CursorOf(3)}");
        after.StatusCode.Should().Be(HttpStatusCode.OK, "rows 4 and 5 follow the cursor without a gap");

        await ExecuteAsync("DELETE FROM messaging.activity WHERE org_id = $1 AND account_id = $2 AND seq = 5", organizationId, bob);
        await AssertResyncAsync(organizationId, CursorOf(3));
    }

    [Fact]
    public async Task ActivityTable_RefusesARowWithoutAConversationExceptInvitationAcceptedAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var insert = "INSERT INTO messaging.activity (org_id, account_id, seq, kind, conversation_id, actor_account_id, created_at) VALUES ($1, $2, $3, $4, NULL, $2, now())";

        await ExecuteAsync(insert, organizationId, bob, 1L, "invitation_accepted");
        var refused = async () => await ExecuteAsync(insert, organizationId, bob, 2L, "mention");

        (await refused.Should().ThrowAsync<Npgsql.PostgresException>()).Which.ConstraintName.Should().Be("activity_conversation_check");
    }

    [Fact]
    public async Task Delta_ARowWithoutAConversationThatIsNotInvitationAccepted_IsDroppedAndTheCursorStillAdvancesAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, bob, 1);
        await ExecuteAsync("ALTER TABLE messaging.activity DROP CONSTRAINT activity_conversation_check");
        try
        {
            await ExecuteAsync(
                "INSERT INTO messaging.activity (org_id, account_id, seq, kind, conversation_id, actor_account_id, created_at) VALUES ($1, $2, 2, 'mention', NULL, $2, now())",
                organizationId, bob);
            await ExecuteAsync("UPDATE messaging.activity_cursors SET last_seq = 2 WHERE org_id = $1 AND account_id = $2", organizationId, bob);

            var page = await OkAsync(SyncAsync(organizationId, Bob));

            page["activity"]!.AsArray().Select(row => row!["kind"]!.GetValue<string>()).Should().Equal(["invitation_accepted"]);
            page["cursor"]!.GetValue<string>().Should().Be(CursorOf(2));
        }
        finally
        {
            await ExecuteAsync("DELETE FROM messaging.activity WHERE conversation_id IS NULL AND kind <> 'invitation_accepted'");
            await ExecuteAsync("ALTER TABLE messaging.activity ADD CONSTRAINT activity_conversation_check CHECK (conversation_id IS NOT NULL OR kind = 'invitation_accepted')");
        }
    }

    [Fact]
    public async Task Delta_APageTokenWhereACursorIsExpectedAndTheOtherWayRound_IsNotAcceptedAsTheOtherKindAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, bob, 3);
        var first = await OkAsync(SyncAsync(organizationId, Bob, "?limit=2"));
        var deltaToken = first["next"]!.GetValue<string>();
        var snapshotToken = (await OkAsync(SnapshotAsync(organizationId, Bob, "?limit=1")))["next"]?.GetValue<string>()
            ?? SyncTokens.Encode(new SnapshotToken(TestCellEpoch.Initial, 0, channelId));

        // A delta page token is a valid since; a snapshot token is not.
        using (var accepted = await SyncAsync(organizationId, Bob, $"?limit=2&since={deltaToken}"))
        {
            accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await AssertResyncAsync(organizationId, snapshotToken);

        // A cursor or a delta token is no snapshot token.
        using var cursorAsAfter = await SnapshotAsync(organizationId, Bob, $"?after={CursorOf(0)}");
        using var deltaAsAfter = await SnapshotAsync(organizationId, Bob, $"?after={deltaToken}");
        cursorAsAfter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        deltaAsAfter.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(cursorAsAfter)).Should().Be("messaging.cursor_invalid");
    }

    [Fact]
    public void Cursor_RoundTripsAndStaysShort()
    {
        var cursor = CursorOf(long.MaxValue - 1, long.MaxValue - 1);

        SyncTokens.TryDecodeSince(cursor, out var epoch, out var seq, out var delta).Should().BeTrue();

        epoch.Should().Be(long.MaxValue - 1);
        seq.Should().Be(long.MaxValue - 1);
        delta.Should().BeNull();
        cursor.Length.Should().BeLessThanOrEqualTo(64);
        cursor.Should().NotContain("=").And.NotContain("+").And.NotContain("/");
        var token = new DeltaToken(7, true, 42, Guid.NewGuid());
        SyncTokens.TryDecodeSince(SyncTokens.Encode(token), out _, out var tokenSeq, out var decoded).Should().BeTrue();
        tokenSeq.Should().Be(42);
        decoded.Should().Be(token);
        SyncTokens.Encode(token).Length.Should().BeLessThanOrEqualTo(128);
    }

    private async Task AssertResyncAsync(Guid organizationId, string? since)
    {
        using var response = await SyncAsync(organizationId, Bob, since is null ? string.Empty : $"?since={since}");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, $"since={since}");
        (await ErrorCodeAsync(response)).Should().Be("messaging.resync_required");
    }
}
