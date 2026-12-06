using System.Globalization;
using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Phase 2 step 19 (docs/contracts/phase-2.md, flow 4 and "Server details (step 19, polls)"): creating a poll, voting, withdrawing, closing, reading with
/// results visibility, and the voter list, with <c>Features:Polls</c> on.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class PollTests(PostgresDatabase database, KeycloakRealm keycloak) : PollTestBase(database, keycloak)
{
    private static readonly string s_epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    public static TheoryData<string, object> InvalidPolls
    {
        get
        {
            var tooLong = new string('x', 301);
            var longOption = new string('y', 101);
            return new()
            {
                { "question", PollBody(question: "   ") },
                { "question", PollBody(question: tooLong) },
                { "options", PollBody(options: ["only one"]) },
                { "options", PollBody(options: ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11"]) },
                { "options.text", PollBody(options: ["fine", ""]) },
                { "options.text", PollBody(options: ["fine", longOption]) },
                { "options.text", PollBody(options: ["fine", "two\nlines"]) },
                { "options.duplicate", PollBody(options: ["Pizza", "pizza"]) },
                { "results_visibility", PollBody(resultsVisibility: "sometimes") },
                { "closes_at", PollBody(closesAt: "tomorrow") },
                { "closes_at", PollBody(closesAt: Iso(DateTimeOffset.UtcNow.AddMinutes(1))) },
                { "closes_at", PollBody(closesAt: Iso(DateTimeOffset.UtcNow.AddDays(91))) },
                { "client_message_id", PollBody(clientMessageId: Guid.Empty) },
            };
        }
    }

    [Fact]
    public async Task CreatePoll_WhenValid_StoresTheMessageAndThePollAndAnnouncesTheMessageAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var alice = await AccountAsync(Alice);

        using var response = await PostPollAsync(organizationId, channelId, Alice, PollBody(question: "  Lunch?  ", multiple: true, anonymous: true, resultsVisibility: "after_closing"));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await ReadJsonAsync(response);
        var message = body["message"]!;
        var messageId = message["id"]!.GetValue<Guid>();
        message["kind"]!.GetValue<string>().Should().Be("poll");
        message["text"]!.GetValue<string>().Should().Be("Lunch?");
        message["seq"]!.GetValue<long>().Should().Be(message["versionSeq"]!.GetValue<long>());
        message["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        var poll = body["poll"]!;
        poll["messageId"]!.GetValue<Guid>().Should().Be(messageId);
        poll["question"]!.GetValue<string>().Should().Be("Lunch?");
        poll["multiple"]!.GetValue<bool>().Should().BeTrue();
        poll["anonymous"]!.GetValue<bool>().Should().BeTrue();
        poll["resultsVisibility"]!.GetValue<string>().Should().Be("after_closing");
        poll["closed"]!.GetValue<bool>().Should().BeFalse();
        poll["resultsVisible"]!.GetValue<bool>().Should().BeFalse();
        poll["options"]!.AsArray().Select(option => option!["text"]!.GetValue<string>()).Should().Equal("Pizza", "Sushi", "Salad");
        poll["options"]!.AsArray().Select(option => option!["optionId"]!.GetValue<int>()).Should().Equal(1, 2, 3);
        Counts(poll).Should().AllBeEquivalentTo((int?)null);
        (DateTimeOffset.Parse(poll["closesAt"]!.GetValue<string>(), CultureInfo.InvariantCulture) - DateTimeOffset.Parse(poll["createdAt"]!.GetValue<string>(), CultureInfo.InvariantCulture))
            .Should().BeCloseTo(TimeSpan.FromDays(30), TimeSpan.FromSeconds(1));

        (await QuerySingleAsync("SELECT question, multiple, anonymous, results_visibility, closes_at, closed_at, voter_count FROM messaging.polls WHERE message_id = $1", messageId))
            .Should().Equal("Lunch?", true, true, "after_closing", DBNull.Value, DBNull.Value, 0);
        (await QuerySingleAsync("SELECT kind, author_account_id, text FROM messaging.messages WHERE id = $1", messageId)).Should().Equal("poll", alice, "Lunch?");
        (await CountAsync("poll_options", messageId)).Should().Be(3);
        var live = Publisher.Messages.Should().ContainSingle().Which;
        live.Message.Kind.Should().Be("poll");
        live.Message.Text.Should().Be("Lunch?");
        (await OutboxAsync(organizationId)).Should().Contain(entry => entry.Type == "messaging.message-posted.v1");
    }

    [Fact]
    public async Task CreatePoll_WhenAnEndTimeIsGiven_StoresItAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var end = DateTimeOffset.UtcNow.AddDays(2);

        var messageId = await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(end));

        var stored = (DateTime)(await QuerySingleAsync("SELECT closes_at FROM messaging.polls WHERE message_id = $1", messageId))[0]!;
        new DateTimeOffset(stored, TimeSpan.Zero).Should().BeCloseTo(end, TimeSpan.FromSeconds(1));
        var poll = await PollAsync(organizationId, messageId, Alice);
        DateTimeOffset.Parse(poll["closesAt"]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().BeCloseTo(end, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task CreatePoll_WhenTheTextsNeedNormalizing_TrimsAndComposesThemAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();

        using var response = await PostPollAsync(organizationId, channelId, Alice, PollBody(question: "  Café today?\r\nYes", options: ["  Café  ", "Tea"]));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var poll = (await ReadJsonAsync(response))["poll"]!;
        poll["question"]!.GetValue<string>().Should().Be("Café today?\nYes");
        poll["options"]![0]!["text"]!.GetValue<string>().Should().Be("Café");
    }

    [Fact]
    public async Task CreatePoll_WhenTheClientMessageIdRepeats_ReturnsTheStoredPollAndStoresNoSecondAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var clientId = Guid.NewGuid();
        using var first = await PostPollAsync(organizationId, channelId, Alice, PollBody(clientMessageId: clientId));
        var firstId = (await ReadJsonAsync(first))["message"]!["id"]!.GetValue<Guid>();

        using var again = await PostPollAsync(organizationId, channelId, Alice, PollBody(question: "Other?", clientMessageId: clientId));

        again.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(again);
        body["message"]!["id"]!.GetValue<Guid>().Should().Be(firstId);
        body["poll"]!["question"]!.GetValue<string>().Should().Be("Lunch?");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.polls WHERE org_id = $1", organizationId)).Should().Equal(1L);
        Publisher.Messages.Should().HaveCount(1);
    }

    [Fact]
    public async Task CreatePoll_WhenTheClientMessageIdBelongsToAPlainMessage_IsRefusedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var clientId = Guid.NewGuid();
        await SendMessageAsync(organizationId, channelId, Alice, "plain", clientId);

        using var response = await PostPollAsync(organizationId, channelId, Alice, PollBody(clientMessageId: clientId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.poll_invalid");
    }

    [Theory]
    [MemberData(nameof(InvalidPolls))]
    public async Task CreatePoll_WhenARuleIsBroken_IsBadRequestWithTheReasonAndStoresNothingAsync(string reason, object body)
    {
        var (organizationId, channelId) = await PollChannelAsync();

        using var response = await PostPollAsync(organizationId, channelId, Alice, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var json = await ReadJsonAsync(response);
        json["code"]!.GetValue<string>().Should().Be("messaging.poll_invalid");
        json["reason"]!.GetValue<string>().Should().Be(reason);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.polls WHERE org_id = $1", organizationId)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE org_id = $1", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task CreatePoll_WhenTheLimitsAreExactlyReached_IsAcceptedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        string[] ten = [.. Enumerable.Range(1, 10).Select(number => $"Option {number}")];

        using var response = await PostPollAsync(organizationId, channelId, Alice, PollBody(question: new string('q', 300), options: ten));

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(response))["poll"]!["options"]!.AsArray().Should().HaveCount(10);
    }

    [Fact]
    public async Task CreatePoll_WhenNotAMember_IsForbiddenAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        await AddMemberAsync(organizationId, Bob, Backroom.Modules.Permissions.Contracts.SystemRoles.Member);

        using var response = await PostPollAsync(organizationId, channelId, Bob, PollBody());

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response)).Should().Be("messaging.not_a_member");
    }

    [Fact]
    public async Task CreatePoll_WhenTheConversationIsArchived_IsConflictAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        await ExecuteAsync("UPDATE messaging.conversations SET archived_at = now() WHERE id = $1", channelId);

        using var response = await PostPollAsync(organizationId, channelId, Alice, PollBody());

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_archived");
    }

    [Fact]
    public async Task CreatePoll_WhenTheCellHasNoEpoch_IsUnavailableAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        CellEpoch.Epoch = null;

        using var response = await PostPollAsync(organizationId, channelId, Alice, PollBody());

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.polls WHERE org_id = $1", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task CreatePoll_WhenTheConversationIsAThread_IsRefusedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        using var reply = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{root}/replies", Alice, new { clientMessageId = Guid.NewGuid(), text = "first" });
        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        var threadId = (await ReadJsonAsync(reply))["threadId"]!.GetValue<Guid>();

        using var response = await PostPollAsync(organizationId, threadId, Alice, PollBody());

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("conversation.thread");
    }

    [Fact]
    public async Task Vote_WhenSingleChoice_CountsItChangesItAndAnnouncesEachChangeAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        var alice = await AccountAsync(Alice);
        var created = await VersionAsync(messageId);

        using var vote = await VoteAsync(organizationId, messageId, Alice, 2);

        vote.StatusCode.Should().Be(HttpStatusCode.OK);
        var poll = await ReadJsonAsync(vote);
        Counts(poll).Should().Equal(0, 1, 0);
        poll["voterCount"]!.GetValue<int>().Should().Be(1);
        Ids(poll, "myOptionIds").Should().Equal(2);
        poll["versionSeq"]!.GetValue<long>().Should().Be(created + 1);
        (await QuerySingleAsync("SELECT voter_count FROM messaging.polls WHERE message_id = $1", messageId)).Should().Equal(1);
        (await QuerySingleAsync("SELECT option_id FROM messaging.poll_votes WHERE message_id = $1 AND account_id = $2", messageId, alice)).Should().Equal(2);

        // Changing the vote moves the count and keeps one voter.
        using var change = await VoteAsync(organizationId, messageId, Alice, 3);
        var changed = await ReadJsonAsync(change);
        Counts(changed).Should().Equal(0, 0, 1);
        changed["voterCount"]!.GetValue<int>().Should().Be(1);
        Ids(changed, "myOptionIds").Should().Equal(3);
        (await CountAsync("poll_votes", messageId)).Should().Be(1);

        (await VersionAsync(messageId)).Should().Be(created + 2);
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(created + 2);
        var live = Publisher.Polls;
        live.Select(item => item.VersionSeq).Should().Equal(created + 1, created + 2);
        live[0].Should().BeEquivalentTo(new Backroom.Modules.Realtime.Contracts.PollChangedPayload(organizationId, channelId, messageId, created + 1, created + 1, s_epoch));
        var events = (await OutboxAsync(organizationId)).Where(entry => entry.Type == "messaging.poll-changed.v1").ToArray();
        events.Should().HaveCount(2);
        events[0].Payload["message_id"]!.GetValue<Guid>().Should().Be(messageId);
        events[0].Payload["version_seq"]!.GetValue<long>().Should().Be(created + 1);
        events[0].Payload["change_seq"]!.GetValue<long>().Should().Be(created + 1);
        events[0].Payload["conversation_id"]!.GetValue<Guid>().Should().Be(channelId);
    }

    [Fact]
    public async Task Vote_WhenMultipleChoice_TakesSeveralOptionsAndReplacesThemAsAWholeAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, multiple: true, resultsVisibility: "always");

        await VoteOkAsync(organizationId, messageId, Alice, 1, 3);
        await VoteOkAsync(organizationId, messageId, Bob, 3);
        var poll = await PollAsync(organizationId, messageId, Alice);

        Counts(poll).Should().Equal(1, 0, 2);
        poll["voterCount"]!.GetValue<int>().Should().Be(2);
        Ids(poll, "myOptionIds").Should().Equal(1, 3);

        await VoteOkAsync(organizationId, messageId, Alice, 2, 3);
        var replaced = await PollAsync(organizationId, messageId, Alice);
        Counts(replaced).Should().Equal(0, 1, 2);
        replaced["voterCount"]!.GetValue<int>().Should().Be(2);
        Ids(replaced, "myOptionIds").Should().Equal(2, 3);
    }

    [Fact]
    public async Task Vote_WhenTheSameChoiceIsSentAgain_ChangesAndAnnouncesNothingAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        var created = await VersionAsync(messageId);
        await VoteOkAsync(organizationId, messageId, Alice, 1);

        await VoteOkAsync(organizationId, messageId, Alice, 1);

        (await VersionAsync(messageId)).Should().Be(created + 1);
        (await QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channelId)).Should().Equal(created + 1);
        (await QuerySingleAsync("SELECT voter_count FROM messaging.polls WHERE message_id = $1", messageId)).Should().Equal(1);
        Publisher.Polls.Should().HaveCount(1);
    }

    [Theory]
    [InlineData("none", "option_ids")]
    [InlineData("unknown", "option_ids")]
    [InlineData("duplicate", "option_ids")]
    [InlineData("twoForSingle", "multiple")]
    public async Task Vote_WhenTheChoiceIsNotValid_IsBadRequestAndChangesNothingAsync(string kind, string reason)
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        int[] ids = kind switch
        {
            "none" => [],
            "unknown" => [4],
            "duplicate" => [1, 1],
            _ => [1, 2],
        };

        using var response = await VoteAsync(organizationId, messageId, Alice, ids);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var json = await ReadJsonAsync(response);
        json["code"]!.GetValue<string>().Should().Be("messaging.poll_vote_invalid");
        json["reason"]!.GetValue<string>().Should().Be(reason);
        (await CountAsync("poll_votes", messageId)).Should().Be(0);
    }

    [Fact]
    public async Task Vote_WhenTheBodyHasNoOptionIds_IsBadRequestAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);

        using var response = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/polls/{messageId}/vote", Alice, new { });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.poll_vote_invalid");
    }

    [Fact]
    public async Task Vote_WhenThePollWasClosed_IsConflictAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        using (await ClosePollAsync(organizationId, messageId, Alice))
        {
        }

        using var vote = await VoteAsync(organizationId, messageId, Bob, 1);
        using var unvote = await UnvoteAsync(organizationId, messageId, Bob);

        foreach (var response in new[] { vote, unvote })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ErrorCodeAsync(response)).Should().Be("messaging.poll_closed");
        }

        (await CountAsync("poll_votes", messageId)).Should().Be(0);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("given")]
    public async Task Vote_WhenTheEndHasPassedButNoJobRanYet_IsConflictAndTheReadShowsItClosedAsync(string end)
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "after_closing");
        await ExecuteAsync(
            end == "default"
                ? "UPDATE messaging.polls SET created_at = now() - interval '31 days' WHERE message_id = $1"
                : "UPDATE messaging.polls SET closes_at = now() - interval '1 minute' WHERE message_id = $1",
            messageId);

        using var vote = await VoteAsync(organizationId, messageId, Bob, 1);

        vote.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(vote)).Should().Be("messaging.poll_closed");
        var poll = await PollAsync(organizationId, messageId, Bob);
        poll["closed"]!.GetValue<bool>().Should().BeTrue();
        poll["closedAt"].Should().NotBeNull();
        poll["resultsVisible"]!.GetValue<bool>().Should().BeTrue("a poll whose end has passed shows its results");
    }

    [Fact]
    public async Task DeleteVote_WhenThePersonVoted_RemovesItsCountsAndAnnouncesItAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, multiple: true, resultsVisibility: "always");
        var created = await VersionAsync(messageId);
        await VoteOkAsync(organizationId, messageId, Alice, 1, 2);
        await VoteOkAsync(organizationId, messageId, Bob, 2);

        using var response = await UnvoteAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var poll = await ReadJsonAsync(response);
        Counts(poll).Should().Equal(0, 1, 0);
        poll["voterCount"]!.GetValue<int>().Should().Be(1);
        Ids(poll, "myOptionIds").Should().BeEmpty();
        (await CountAsync("poll_votes", messageId)).Should().Be(1);
        Publisher.Polls.Select(item => item.VersionSeq).Should().Equal(created + 1, created + 2, created + 3);
    }

    [Fact]
    public async Task DeleteVote_WhenThePersonDidNotVote_ChangesAndAnnouncesNothingAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        var created = await VersionAsync(messageId);

        using var response = await UnvoteAsync(organizationId, messageId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await VersionAsync(messageId)).Should().Be(created);
        Publisher.Polls.Should().BeEmpty();
    }

    [Fact]
    public async Task Get_WhenResultsAreAlwaysVisible_ShowsCountsToAReaderWhoDidNotVoteAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        await VoteOkAsync(organizationId, messageId, Alice, 1);

        var poll = await PollAsync(organizationId, messageId, Bob);

        poll["resultsVisible"]!.GetValue<bool>().Should().BeTrue();
        Counts(poll).Should().Equal(1, 0, 0);
        poll["voterCount"]!.GetValue<int>().Should().Be(1);
        Ids(poll, "myOptionIds").Should().BeEmpty("a vote is returned only to the voter");
    }

    [Fact]
    public async Task Get_WhenResultsShowAfterVoting_HidesCountsUntilTheReaderVotedOrThePollClosedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "after_voting");
        await VoteOkAsync(organizationId, messageId, Alice, 1);

        var before = await PollAsync(organizationId, messageId, Bob);
        before["resultsVisible"]!.GetValue<bool>().Should().BeFalse();
        Counts(before).Should().AllBeEquivalentTo((int?)null);
        before["voterCount"].Should().BeNull();

        await VoteOkAsync(organizationId, messageId, Bob, 2);
        var after = await PollAsync(organizationId, messageId, Bob);
        after["resultsVisible"]!.GetValue<bool>().Should().BeTrue();
        Counts(after).Should().Equal(1, 1, 0);

        await UnvoteOkAsync(organizationId, messageId, Bob);
        (await PollAsync(organizationId, messageId, Bob))["resultsVisible"]!.GetValue<bool>().Should().BeFalse("withdrawing the vote hides the results again");

        using (await ClosePollAsync(organizationId, messageId, Alice))
        {
        }

        var closed = await PollAsync(organizationId, messageId, Bob);
        closed["resultsVisible"]!.GetValue<bool>().Should().BeTrue();
        Counts(closed).Should().Equal(1, 0, 0);
    }

    [Fact]
    public async Task Get_WhenResultsShowAfterClosing_HidesCountsEvenFromVotersUntilTheCloseAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "after_closing");
        await VoteOkAsync(organizationId, messageId, Bob, 3);

        using var voteAnswer = await VoteAsync(organizationId, messageId, Alice, 3);
        var voted = await ReadJsonAsync(voteAnswer);
        voted["resultsVisible"]!.GetValue<bool>().Should().BeFalse();
        Counts(voted).Should().AllBeEquivalentTo((int?)null);
        Ids(voted, "myOptionIds").Should().Equal(3);

        using (await ClosePollAsync(organizationId, messageId, Alice))
        {
        }

        var closed = await PollAsync(organizationId, messageId, Bob);
        closed["resultsVisible"]!.GetValue<bool>().Should().BeTrue();
        Counts(closed).Should().Equal(0, 0, 2);
        closed["closed"]!.GetValue<bool>().Should().BeTrue();
        closed["closedAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task Close_ByTheCreator_ClosesTakesTheNextNumberAndAnnouncesItAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        var created = await VersionAsync(messageId);
        await VoteOkAsync(organizationId, messageId, Bob, 1);

        using var response = await ClosePollAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var poll = await ReadJsonAsync(response);
        poll["closed"]!.GetValue<bool>().Should().BeTrue();
        poll["versionSeq"]!.GetValue<long>().Should().Be(created + 2);
        (await QuerySingleAsync("SELECT closed_at IS NOT NULL FROM messaging.polls WHERE message_id = $1", messageId)).Should().Equal(true);
        Publisher.Polls.Select(item => item.VersionSeq).Should().Equal(created + 1, created + 2);
        (await OutboxAsync(organizationId)).Count(entry => entry.Type == "messaging.poll-changed.v1").Should().Be(2);
    }

    [Fact]
    public async Task Close_ByAnotherMember_IsForbiddenAndAnAlreadyClosedPollIsConflictAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Bob);

        using var other = await ClosePollAsync(organizationId, messageId, Alice);
        other.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(other)).Should().Be("messaging.poll_not_creator");

        using var first = await ClosePollAsync(organizationId, messageId, Bob);
        using var second = await ClosePollAsync(organizationId, messageId, Bob);
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(second)).Should().Be("messaging.poll_closed");
    }

    [Fact]
    public async Task Voters_WhenThePollIsNotAnonymous_ListsThemNewestFirstWithKeysetPagingAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        var silent = await AddSilentMemberAsync(organizationId);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        await VoteOkAsync(organizationId, messageId, Alice, 1);
        await VoteOkAsync(organizationId, messageId, Bob, 1);
        await ExecuteAsync(
            "INSERT INTO messaging.poll_votes (org_id, message_id, account_id, option_id, created_at) VALUES ($1, $2, $3, 1, now() + interval '1 minute')",
            organizationId, messageId, silent);

        using var first = await VotersAsync(organizationId, messageId, 1, Bob, "?limit=2");
        first.StatusCode.Should().Be(HttpStatusCode.OK);
        var firstPage = await ReadJsonAsync(first);
        firstPage["items"]!.AsArray().Select(item => item!["accountId"]!.GetValue<Guid>()).Should().Equal(silent, bob);
        firstPage["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        var next = firstPage["next"]!.GetValue<string>();

        using var second = await VotersAsync(organizationId, messageId, 1, Bob, $"?limit=2&after={Uri.EscapeDataString(next)}");
        var secondPage = await ReadJsonAsync(second);
        secondPage["items"]!.AsArray().Select(item => item!["accountId"]!.GetValue<Guid>()).Should().Equal(alice);
        secondPage["next"].Should().BeNull();

        using var other = await VotersAsync(organizationId, messageId, 2, Bob);
        (await ReadJsonAsync(other))["items"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public async Task Voters_WhenTheResultsAreNotShownToTheReaderYet_IsForbiddenAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "after_voting");
        await VoteOkAsync(organizationId, messageId, Alice, 1);

        using var hidden = await VotersAsync(organizationId, messageId, 1, Bob);
        hidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(hidden)).Should().Be("messaging.poll_results_hidden");

        await VoteOkAsync(organizationId, messageId, Bob, 2);
        using var shown = await VotersAsync(organizationId, messageId, 1, Bob);
        shown.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Voters_WhenTheOptionIsUnknownOrTheQueryIsBad_IsRefusedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");

        using var option = await VotersAsync(organizationId, messageId, 9, Alice);
        using var limit = await VotersAsync(organizationId, messageId, 1, Alice, "?limit=0");
        using var tooMany = await VotersAsync(organizationId, messageId, 1, Alice, "?limit=101");
        using var cursor = await VotersAsync(organizationId, messageId, 1, Alice, "?after=garbage");

        option.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(option)).Should().Be("messaging.poll_voters_not_found");
        (await ErrorCodeAsync(limit)).Should().Be("messaging.page_invalid");
        (await ErrorCodeAsync(tooMany)).Should().Be("messaging.page_invalid");
        (await ErrorCodeAsync(cursor)).Should().Be("messaging.cursor_invalid");
    }

    [Fact]
    public async Task Get_WhenTheIdIsNotAPoll_IsNotFoundForEveryRouteAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var plain = (await SendMessageAsync(organizationId, channelId, Alice, "plain"))["id"]!.GetValue<Guid>();

        using var get = await GetPollAsync(organizationId, plain, Alice);
        using var vote = await VoteAsync(organizationId, plain, Alice, 1);
        using var unvote = await UnvoteAsync(organizationId, plain, Alice);
        using var close = await ClosePollAsync(organizationId, plain, Alice);
        using var unknown = await GetPollAsync(organizationId, Guid.NewGuid(), Alice);

        foreach (var response in new[] { get, vote, unvote, close, unknown })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.poll_not_found");
        }
    }

    [Fact]
    public async Task Vote_WhenTheConversationIsArchived_IsConflictButTheReadStillWorksAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        await ExecuteAsync("UPDATE messaging.conversations SET archived_at = now() WHERE id = $1", channelId);

        using var vote = await VoteAsync(organizationId, messageId, Bob, 1);
        using var read = await GetPollAsync(organizationId, messageId, Bob);

        vote.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(vote)).Should().Be("messaging.conversation_archived");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Vote_WhenTheReaderLeftTheChannel_IsForbiddenButTheyStillReadAPublicPollAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        using var vote = await VoteAsync(organizationId, messageId, Bob, 1);
        using var read = await GetPollAsync(organizationId, messageId, Bob);

        vote.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(vote)).Should().Be("messaging.not_a_member");
        read.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Vote_WhenMoreThan30AreSentInAMinute_IsRateLimitedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);

        for (var number = 0; number < 30; number++)
        {
            using var response = await VoteAsync(organizationId, messageId, Bob, (number % 3) + 1);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var limited = await VoteAsync(organizationId, messageId, Bob, 1);

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(limited)).Should().Be("messaging.rate_limited");
        limited.Headers.RetryAfter.Should().NotBeNull();
    }

    [Fact]
    public async Task List_WhenAPollIsInTheConversation_CarriesItsKindAndQuestionAsTheTextAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);

        using var page = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?limit=10", Bob);
        using var changes = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?changed_after=0&epoch={s_epoch}", Bob);

        foreach (var response in new[] { page, changes })
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var item = (await ReadJsonAsync(response))["items"]!.AsArray().Single(entry => entry!["id"]!.GetValue<Guid>() == messageId)!;
            item["kind"]!.GetValue<string>().Should().Be("poll");
            item["text"]!.GetValue<string>().Should().Be("Lunch?");
            item["blocks"]!.AsArray().Should().NotBeEmpty();
            item["poll"].Should().BeNull("a client reads GET /polls/{id}; the page carries no counts");
        }
    }

    [Fact]
    public async Task Edit_WhenTheMessageIsAPoll_IsConflictAndChangesNothingAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        var created = await VersionAsync(messageId);
        var blocks = System.Text.Json.Nodes.JsonNode.Parse("""[{"type":"paragraph","children":[{"type":"text","text":"changed"}]}]""");

        using var response = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, new { blocks });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_editable");
        (await QuerySingleAsync("SELECT text, version_seq FROM messaging.messages WHERE id = $1", messageId)).Should().Equal("Lunch?", created);
    }

    [Fact]
    public async Task Reply_WhenTheRootIsAPoll_IsRefusedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);

        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{messageId}/replies", Alice, new { clientMessageId = Guid.NewGuid(), text = "in a thread" });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.thread_invalid");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1 AND kind = 'thread'", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Forward_WhenTheMessageIsAPoll_IsRefusedAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);

        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/messages/{messageId}/forward", Alice, new { targets = new object[] { new { conversationId = other } }, clientRequestId = Guid.NewGuid() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.forward_invalid");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE org_id = $1 AND forward_of_message_id IS NOT NULL", organizationId)).Should().Equal(0L);
    }

    private static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private async Task UnvoteOkAsync(Guid organizationId, Guid messageId, string username)
    {
        using var response = await UnvoteAsync(organizationId, messageId, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
