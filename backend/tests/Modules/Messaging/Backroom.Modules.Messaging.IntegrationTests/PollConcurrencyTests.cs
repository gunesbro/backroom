using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Many people changing one poll at once (docs/contracts/phase-2.md, "Server details (step 19, polls)"): the poll row lock serializes the writers, so the
/// stored counts always equal the vote rows, and a vote, a delete and a close of one poll never deadlock (the lock order is the poll row, then the conversation).
/// The voters call the service in the organization's unit of work, as the endpoints do, so they need no sign-in.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class PollConcurrencyTests(PostgresDatabase database, KeycloakRealm keycloak) : PollTestBase(database, keycloak)
{
    private const int Voters = 16;

    [Fact]
    public async Task Vote_WhenManyPeopleVoteAtOnce_KeepsTheCountsEqualToTheVoteRowsAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, multiple: true, resultsVisibility: "always");
        var accounts = await AddMembersAsync(organizationId, channelId, Voters);

        // Everyone votes twice (the second vote replaces the first), at the same time.
        var work = accounts.Select(async (account, index) =>
        {
            await VoteAsAsync(organizationId, account, messageId, 1 + index % 3);
            await VoteAsAsync(organizationId, account, messageId, 1 + (index + 1) % 3, 1 + (index + 2) % 3);
        });
        await Task.WhenAll(work);

        (await QuerySingleAsync(
            """
            SELECT count(*) FROM messaging.poll_options o
            WHERE o.message_id = $1 AND o.vote_count <> (SELECT count(*) FROM messaging.poll_votes v WHERE v.message_id = o.message_id AND v.option_id = o.option_id)
            """,
            messageId)).Should().Equal(0L); // the count of every option equals its vote rows
        (await QuerySingleAsync("SELECT count(DISTINCT account_id) FROM messaging.poll_votes WHERE message_id = $1", messageId)).Should().Equal((long)Voters);
        (await QuerySingleAsync("SELECT voter_count FROM messaging.polls WHERE message_id = $1", messageId)).Should().Equal(Voters);
        (await QuerySingleAsync("SELECT sum(vote_count) FROM messaging.poll_options WHERE message_id = $1", messageId)).Should().Equal((long)Voters * 2);
    }

    [Fact]
    public async Task Poll_WhenVotesADeleteAndACloseRaceOnePoll_NeverDeadlocksAndLeavesAConsistentStateAsync()
    {
        for (var round = 0; round < 4; round++)
        {
            var (organizationId, channelId) = await PollChannelAsync();
            var messageId = await CreatePollAsync(organizationId, channelId, Alice, anonymous: round % 2 == 0, resultsVisibility: "always");
            var accounts = await AddMembersAsync(organizationId, channelId, 8);
            var alice = await AccountAsync(Alice);
            var failures = new System.Collections.Concurrent.ConcurrentBag<Exception>();

            async Task RunAsync(Func<IServiceProvider, Task> action)
            {
                try
                {
                    await InOrganizationAsync(organizationId, action);
                }
#pragma warning disable CA1031 // The test collects whatever a racing writer throws (a deadlock is a PostgresException 40P01).
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    failures.Add(exception);
                }
            }

            var work = accounts.Select(account => RunAsync(services => services.GetRequiredService<MessageService>().VoteAsync(account, messageId, [1], CancellationToken)))
                .Concat(accounts.Take(3).Select(account => RunAsync(services => services.GetRequiredService<MessageService>().RemoveVoteAsync(account, messageId, CancellationToken))))
                .Append(RunAsync(services => services.GetRequiredService<MessageService>().ClosePollAsync(alice, messageId, CancellationToken)))
                .Append(RunAsync(services => services.GetRequiredService<MessageService>().DeleteAsync(alice, messageId, CancellationToken)));
            await Task.WhenAll(work);

            failures.Should().BeEmpty("no writer fails, in particular none with a deadlock (40P01)");
            var polls = (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.polls WHERE message_id = $1", messageId))[0]!;
            var votes = await CountAsync("poll_votes", messageId);
            if ((await QuerySingleAsync("SELECT deleted_at IS NOT NULL FROM messaging.messages WHERE id = $1", messageId))[0] is true)
            {
                polls.Should().Be(0);
                votes.Should().Be(0);
                (await CountAsync("poll_options", messageId)).Should().Be(0);
            }
            else
            {
                polls.Should().Be(1);
            }
        }
    }

    private async Task VoteAsAsync(Guid organizationId, Guid account, Guid messageId, params int[] optionIds) =>
        await InOrganizationAsync(
            organizationId,
            async services => (await services.GetRequiredService<MessageService>().VoteAsync(account, messageId, optionIds, CancellationToken)).IsSuccess.Should().BeTrue());

    private async Task<Guid[]> AddMembersAsync(Guid organizationId, Guid channelId, int count)
    {
        var accounts = new Guid[count];
        for (var index = 0; index < count; index++)
        {
            accounts[index] = await AddSilentMemberAsync(organizationId);
            await ExecuteAsync(
                """
                INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
                VALUES ($1, $2, $3, 'member', now(), 0, $3)
                """,
                organizationId, channelId, accounts[index]);
        }

        return accounts;
    }
}
