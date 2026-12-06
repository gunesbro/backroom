using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Privacy rules of polls (docs/contracts/phase-2.md, flow 4 and the privacy table, "Anonymous polls"; CLAUDE.md, "Privacy rules"): nothing ties a vote to a person
/// in an anonymous poll, closing and deleting erase the vote rows (checked in the tables), a vote is returned only to the voter, and Owner and Admin roles
/// give nothing in a conversation they are not in.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class PollPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : PollTestBase(database, keycloak)
{
    [Fact]
    public async Task ClosePoll_WhenAnonymous_DeletesVoteRowsAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, multiple: true, anonymous: true, resultsVisibility: "always");
        await VoteOkAsync(organizationId, messageId, Alice, 1, 2);
        await VoteOkAsync(organizationId, messageId, Bob, 2);
        (await CountAsync("poll_votes", messageId)).Should().Be(3);

        using var response = await ClosePollAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountAsync("poll_votes", messageId)).Should().Be(0, "an anonymous poll keeps no vote-to-person row once it is closed");
        (await QuerySingleAsync("SELECT vote_count FROM messaging.poll_options WHERE message_id = $1 AND option_id = 2", messageId)).Should().Equal(2);
        (await QuerySingleAsync("SELECT voter_count, closed_at IS NOT NULL FROM messaging.polls WHERE message_id = $1", messageId)).Should().Equal(2, true);
        var closed = await PollAsync(organizationId, messageId, Bob);
        Counts(closed).Should().Equal(1, 2, 0);
        Ids(closed, "myOptionIds").Should().BeEmpty("the mapping is gone, so not even the voter gets it back");
    }

    [Fact]
    public async Task ClosePoll_WhenNotAnonymous_KeepsTheVoteRowsAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        await VoteOkAsync(organizationId, messageId, Bob, 1);

        using var response = await ClosePollAsync(organizationId, messageId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountAsync("poll_votes", messageId)).Should().Be(1);
        using var voters = await VotersAsync(organizationId, messageId, 1, Alice);
        (await ReadJsonAsync(voters))["items"]!.AsArray().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteMessage_WhenPoll_DeletesVotesAsync(bool anonymous)
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, anonymous: anonymous, resultsVisibility: "always");
        await VoteOkAsync(organizationId, messageId, Alice, 1);
        await VoteOkAsync(organizationId, messageId, Bob, 2);

        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountAsync("poll_votes", messageId)).Should().Be(0);
        (await CountAsync("poll_options", messageId)).Should().Be(0);
        (await CountAsync("polls", messageId)).Should().Be(0);
        (await QuerySingleAsync("SELECT text, blocks, deleted_at IS NOT NULL FROM messaging.messages WHERE id = $1", messageId)).Should().Equal(new object?[] { DBNull.Value, DBNull.Value, true });
        using var read = await GetPollAsync(organizationId, messageId, Bob);
        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var vote = await VoteAsync(organizationId, messageId, Bob, 1);
        vote.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteMessage_WhenAModeratorDeletesAnonymousPoll_ErasesItTooAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Bob, anonymous: true);
        await VoteOkAsync(organizationId, messageId, Bob, 1);

        // Alice is the owner of the organization and holds the moderator permission for public channels.
        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountAsync("poll_votes", messageId)).Should().Be(0);
        (await CountAsync("polls", messageId)).Should().Be(0);
    }

    [Fact]
    public async Task AnonymousPoll_WhenSomeoneElseVoted_ReturnsNoVoteToPersonDataAnywhereAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, multiple: true, anonymous: true, resultsVisibility: "always");
        using var aliceVote = await VoteAsync(organizationId, messageId, Alice, 1, 3);
        using var bobVote = await VoteAsync(organizationId, messageId, Bob, 2);

        // Every answer a reader gets: the vote answers, the read, the close, the message pages and the voter list.
        var creatorRead = await PollAsync(organizationId, messageId, Alice);
        var readerRead = await PollAsync(organizationId, messageId, Bob);
        using var close = await ClosePollAsync(organizationId, messageId, Alice);
        using var page = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", Bob);
        using var voters = await VotersAsync(organizationId, messageId, 1, Alice);

        Ids(readerRead, "myOptionIds").Should().Equal([2], "a voter sees only their own choice");
        Ids(creatorRead, "myOptionIds").Should().Equal([1, 3], "the creator sees only their own choice too");
        voters.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(voters)).Should().Be("messaging.poll_voters_not_found");
        foreach (var answer in new[] { aliceVote, bobVote, close, page })
        {
            var text = await answer.Content.ReadAsStringAsync(CancellationToken);
            text.Should().NotContain(bob.ToString(), "no answer names another person next to a poll");
        }

        (await aliceVote.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("accountId");
        (await bobVote.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(alice.ToString());

        // The live events and the outbox carry ids of the poll and numbers, never a person's choice.
        Publisher.Polls.Should().NotBeEmpty();
        foreach (var live in Publisher.Polls)
        {
            System.Text.Json.JsonSerializer.Serialize(live).Should().NotContain(alice.ToString()).And.NotContain(bob.ToString());
        }

        (await OutboxAsync(organizationId)).Should().NotContain(entry => entry.Type == "messaging.poll-changed.v1");

        // The logs name ids, never a person's vote or the texts of the poll.
        var logs = string.Join('\n', Logs.Entries);
        logs.Should().NotContain("Pizza").And.NotContain("Lunch?");
    }

    [Fact]
    public async Task Poll_WhenARoleHasNoMembership_IsNotFoundOnEveryRouteAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "Secret");
        var messageId = await CreatePollAsync(organizationId, secret, Alice, resultsVisibility: "always");
        await VoteOkAsync(organizationId, messageId, Alice, 1);

        using var get = await GetPollAsync(organizationId, messageId, Bob);
        using var vote = await VoteAsync(organizationId, messageId, Bob, 1);
        using var unvote = await UnvoteAsync(organizationId, messageId, Bob);
        using var close = await ClosePollAsync(organizationId, messageId, Bob);
        using var voters = await VotersAsync(organizationId, messageId, 1, Bob);
        using var create = await PostPollAsync(organizationId, secret, Bob, PollBody());
        using var unknown = await GetPollAsync(organizationId, Guid.NewGuid(), Bob);

        foreach (var response in new[] { get, vote, unvote, close })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.poll_not_found");
        }

        voters.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(voters)).Should().Be("messaging.poll_voters_not_found");
        create.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(create)).Should().Be("messaging.conversation_not_found");
        (await ErrorCodeAsync(unknown)).Should().Be("messaging.poll_not_found");
        (await CountAsync("poll_votes", messageId)).Should().Be(1);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.polls WHERE org_id = $1", organizationId)).Should().Equal(1L);
    }

    [Fact]
    public async Task Get_WhenAnAnonymousPollIsPastItsEndBeforeTheJobRan_ShowsNoOwnChoiceAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true, resultsVisibility: "always");
        await VoteOkAsync(organizationId, messageId, Bob, 2);
        Ids(await PollAsync(organizationId, messageId, Bob), "myOptionIds").Should().Equal(2);
        await ExecuteAsync("UPDATE messaging.polls SET closes_at = now() - interval '1 minute' WHERE message_id = $1", messageId);
        (await CountAsync("poll_votes", messageId)).Should().Be(1, "the closing job has not run");

        var poll = await PollAsync(organizationId, messageId, Bob);

        poll["closed"]!.GetValue<bool>().Should().BeTrue();
        Ids(poll, "myOptionIds").Should().BeEmpty("the vote rows of an anonymous poll are not read back once its end has passed");
        Counts(poll).Should().Equal(0, 1, 0);
    }

    [Fact]
    public async Task Poll_WhenOwnerOrAdminIsNotInADmGroupDmOrLeftThePrivateChannel_IsNotFoundOnEveryRouteAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var dave = await AddSilentMemberAsync(organizationId);

        // Alice (the owner) is outside Bob's DM with Carol and Bob's group DM; Bob (an admin) left the private channel after voting.
        using var dm = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Bob, new { accountIds = new[] { carol } });
        using var group = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Bob, new { accountIds = new[] { carol, dave } });
        var dmId = (await ReadJsonAsync(dm))["id"]!.GetValue<Guid>();
        var groupId = (await ReadJsonAsync(group))["id"]!.GetValue<Guid>();
        var dmPoll = await CreatePollAsync(organizationId, dmId, Bob, resultsVisibility: "always");
        var groupPoll = await CreatePollAsync(organizationId, groupId, Bob, resultsVisibility: "always");
        await VoteOkAsync(organizationId, dmPoll, Bob, 1);
        await VoteOkAsync(organizationId, groupPoll, Bob, 1);

        var secret = await CreatePrivateChannelAsync(organizationId, Alice, "Secret", bob);
        var privatePoll = await CreatePollAsync(organizationId, secret, Alice, resultsVisibility: "always");
        await VoteOkAsync(organizationId, privatePoll, Bob, 1);
        using var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{secret}/leave", Bob, new { });
        leave.IsSuccessStatusCode.Should().BeTrue();

        foreach (var (messageId, viewer) in new[] { (dmPoll, Alice), (groupPoll, Alice), (privatePoll, Bob) })
        {
            using var get = await GetPollAsync(organizationId, messageId, viewer);
            using var vote = await VoteAsync(organizationId, messageId, viewer, 2);
            using var unvote = await UnvoteAsync(organizationId, messageId, viewer);
            using var close = await ClosePollAsync(organizationId, messageId, viewer);
            using var voters = await VotersAsync(organizationId, messageId, 1, viewer);

            foreach (var response in new[] { get, vote, unvote, close, voters })
            {
                response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            }

            (await CountAsync("poll_votes", messageId)).Should().Be(1, "what an outsider sends changes nothing");
        }
    }

    [Fact]
    public async Task Poll_WhenReadThroughAnotherOrganization_IsNotFoundAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        var otherOrganization = await ProvisionForAsync(Alice);

        using var get = await GetPollAsync(otherOrganization, messageId, Alice);
        using var vote = await VoteAsync(otherOrganization, messageId, Alice, 1);
        using var close = await ClosePollAsync(otherOrganization, messageId, Alice);
        using var voters = await VotersAsync(otherOrganization, messageId, 1, Alice);

        foreach (var response in new[] { get, vote, close, voters })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await CountAsync("poll_votes", messageId)).Should().Be(0);
    }

    [Fact]
    public async Task RowLevelSecurity_WhenAnotherOrganizationIsEntered_ShowsNoRowsAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice);
        await VoteOkAsync(organizationId, messageId, Bob, 1);

        // As the application role, in another organization's context, none of the three tables shows a row (row-level security, forced).
        var otherOrganization = Guid.NewGuid();
        await using var connection = new Npgsql.NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var set = new Npgsql.NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            set.Parameters.Add(new Npgsql.NpgsqlParameter { Value = otherOrganization.ToString() });
            await set.ExecuteScalarAsync(CancellationToken);
        }

        await using var count = new Npgsql.NpgsqlCommand(
            "SELECT (SELECT count(*) FROM messaging.polls), (SELECT count(*) FROM messaging.poll_options), (SELECT count(*) FROM messaging.poll_votes)", connection, transaction);
        await using var reader = await count.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).Should().BeTrue();
        new[] { reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2) }.Should().Equal([0L, 0L, 0L]);
    }
}
