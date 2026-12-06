using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.Modules.Messaging.Application.Polls;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The poll closing job and its consumer (docs/contracts/phase-2.md, flow 4 "Polls", "Closing job"; docs/adr/0006, 0010 and 0012): polls past their effective end
/// are closed in bounded batches as the maintenance role, at the end (not at the time the job ran), with the vote rows of anonymous polls deleted, the message's
/// <c>version_seq</c> and the conversation's <c>change_seq</c> moved on, and one <c>messaging.poll-closed.v1</c> event (ids and a number) each; the consumer alone
/// publishes <c>PollChanged</c> for it.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class PollCloseJobTests(PostgresDatabase database, KeycloakRealm keycloak) : PollTestBase(database, keycloak)
{
    [Fact]
    public async Task PollCloseJob_WhenNoEndTimeAndOlderThan30Days_ClosesAndDeletesVoteRowsAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var poll = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true);
        await VoteOkAsync(organizationId, poll, Alice, 1);
        await VoteOkAsync(organizationId, poll, Bob, 1);
        (await CountAsync("poll_votes", poll)).Should().Be(2);
        var versionBefore = await VersionAsync(poll);
        var changeBefore = await ChangeSeqAsync(channelId);
        Time.Advance(TimeSpan.FromDays(30) + TimeSpan.FromMinutes(1));

        var closed = await RunAsync(NewJob());

        closed.Should().Be(1);
        (await CountAsync("poll_votes", poll)).Should().Be(0, "an anonymous poll keeps no vote rows");
        (await QuerySingleAsync("SELECT closed_at = created_at + interval '720 hours', voter_count FROM messaging.polls WHERE message_id = $1", poll)).Should().Equal(true, 2);
        (await QuerySingleAsync("SELECT sum(vote_count)::int FROM messaging.poll_options WHERE message_id = $1", poll)).Should().Equal(2);
        (await VersionAsync(poll)).Should().Be(changeBefore + 1).And.BeGreaterThan(versionBefore);
        (await ChangeSeqAsync(channelId)).Should().Be(changeBefore + 1);
        var view = await PollAsync(organizationId, poll, Alice);
        view["closed"]!.GetValue<bool>().Should().BeTrue();
        view["closedAt"]!.GetValue<DateTimeOffset>().Should().Be(view["closesAt"]!.GetValue<DateTimeOffset>(), "closed at its end, not at the time the job ran");
        view["myOptionIds"]!.AsArray().Should().BeEmpty();
        var events = await ClosedEventsAsync(organizationId);
        var payload = events.Should().ContainSingle().Which;
        var json = System.Text.Json.JsonDocument.Parse(payload).RootElement;
        json.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("event_id", "org_id", "occurred_at", "conversation_id", "message_id", "version_seq");
        json.GetProperty("message_id").GetGuid().Should().Be(poll);
        json.GetProperty("conversation_id").GetGuid().Should().Be(channelId);
        json.GetProperty("version_seq").GetInt64().Should().Be(changeBefore + 1);
        Encoding.UTF8.GetString(payload).Should().NotContain("Lunch").And.NotContain("Pizza");
    }

    [Fact]
    public async Task PollCloseJob_WhenTheEndTimeHasPassed_ClosesAtTheEndNotAtNowAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var end = Time.GetUtcNow().AddMinutes(10);
        var poll = await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(end));
        Time.Advance(TimeSpan.FromHours(5));

        (await RunAsync(NewJob())).Should().Be(1);

        var closedAt = new DateTimeOffset(DateTime.SpecifyKind((DateTime)(await QuerySingleAsync("SELECT closed_at FROM messaging.polls WHERE message_id = $1", poll))[0]!, DateTimeKind.Utc));
        closedAt.Should().BeCloseTo(end, TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task PollCloseJob_WhenNotDueYet_ClosesNothingAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var withEnd = await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(Time.GetUtcNow().AddMinutes(10)));
        var withoutEnd = await CreatePollAsync(organizationId, channelId, Alice);
        Time.Advance(TimeSpan.FromMinutes(9));
        var version = await VersionAsync(withEnd);

        (await RunAsync(NewJob())).Should().Be(0);
        Time.Advance(TimeSpan.FromDays(29));
        (await RunAsync(NewJob())).Should().Be(1, "only the poll with an end time that has passed");

        (await QuerySingleAsync("SELECT closed_at IS NULL FROM messaging.polls WHERE message_id = $1", withoutEnd)).Should().Equal(true);
        (await QuerySingleAsync("SELECT closed_at IS NOT NULL FROM messaging.polls WHERE message_id = $1", withEnd)).Should().Equal(true);
        (await VersionAsync(withEnd)).Should().BeGreaterThan(version);
    }

    [Fact]
    public async Task PollCloseJob_WhenNotAnonymous_KeepsTheVotesAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var poll = await CreatePollAsync(organizationId, channelId, Alice, anonymous: false, closesAt: Iso(Time.GetUtcNow().AddMinutes(10)));
        await VoteOkAsync(organizationId, poll, Alice, 1);
        await VoteOkAsync(organizationId, poll, Bob, 2);
        Time.Advance(TimeSpan.FromMinutes(11));

        (await RunAsync(NewJob())).Should().Be(1);

        (await CountAsync("poll_votes", poll)).Should().Be(2, "who voted for what stays visible in a poll that is not anonymous");
        using var voters = await VotersAsync(organizationId, poll, 1, Alice);
        voters.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task PollCloseJob_WhenTheApiClosedOrDeletedThePollMeanwhile_SkipsItAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var closes = Iso(Time.GetUtcNow().AddMinutes(10));
        var byCreator = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true, closesAt: closes);
        var deleted = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true, closesAt: closes);
        var open = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true, closesAt: closes);
        using (var close = await ClosePollAsync(organizationId, byCreator, Alice))
        {
            close.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var delete = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{deleted}", Alice, null))
        {
            delete.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);
        }

        var closedAt = (await QuerySingleAsync("SELECT closed_at FROM messaging.polls WHERE message_id = $1", byCreator))[0];
        var version = await VersionAsync(byCreator);
        Time.Advance(TimeSpan.FromHours(1));

        (await RunAsync(NewJob())).Should().Be(1, "only the open one");

        (await QuerySingleAsync("SELECT closed_at FROM messaging.polls WHERE message_id = $1", byCreator))[0].Should().Be(closedAt);
        (await VersionAsync(byCreator)).Should().Be(version);
        (await CountAsync("polls", deleted)).Should().Be(0);
        var events = (await ClosedEventsAsync(organizationId)).Select(payload => System.Text.Json.JsonDocument.Parse(payload).RootElement.GetProperty("message_id").GetGuid());
        events.Should().Equal(open);
    }

    [Fact]
    public async Task PollCloseJob_WhenAPollRowIsLockedByAnotherTransaction_SkipsItUntilItIsFreeAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var poll = await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(Time.GetUtcNow().AddMinutes(10)));
        Time.Advance(TimeSpan.FromHours(1));
        await using (var holder = new NpgsqlConnection(Database.SuperuserConnectionString))
        {
            await holder.OpenAsync(CancellationToken);
            await using var transaction = await holder.BeginTransactionAsync(CancellationToken);
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM messaging.polls WHERE message_id = $1 FOR UPDATE", holder, transaction))
            {
                lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = poll });
                await lockRow.ExecuteScalarAsync(CancellationToken);
            }

            (await RunAsync(NewJob())).Should().Be(0, "the API holds the row; the job does not wait for it");
            await transaction.RollbackAsync(CancellationToken);
        }

        (await RunAsync(NewJob())).Should().Be(1);
    }

    [Fact]
    public async Task PollCloseJob_WithMoreDuePollsThanABatch_WorksInBoundedBatchesAndGivesEachItsOwnNumberAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var polls = new List<Guid>();
        for (var n = 0; n < 5; n++)
        {
            polls.Add(await CreatePollAsync(organizationId, channelId, Alice, anonymous: n % 2 == 0, closesAt: Iso(Time.GetUtcNow().AddMinutes(10 + n))));
        }

        var changeBefore = await ChangeSeqAsync(channelId);
        Time.Advance(TimeSpan.FromHours(1));
        var job = NewJob(batchSize: 2);
        var batches = new List<int>();
        await using var connection = await OpenMaintenanceAsync();
        int handled;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
            await transaction.CommitAsync(CancellationToken);
            batches.Add(handled);
        }
        while (handled == job.BatchSize);

        batches.Should().Equal(2, 2, 1);
        var versions = new List<long>();
        foreach (var poll in polls)
        {
            versions.Add(await VersionAsync(poll));
        }

        versions.Should().OnlyHaveUniqueItems().And.OnlyContain(version => version > changeBefore && version <= changeBefore + 5);
        (await ChangeSeqAsync(channelId)).Should().Be(changeBefore + 5);
        (await ClosedEventsAsync(organizationId)).Should().HaveCount(5);
    }

    [Fact]
    public async Task PollCloseJob_TwoJobsAtOnce_CloseEveryPollExactlyOnceAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var polls = new List<Guid>();
        for (var n = 0; n < 12; n++)
        {
            polls.Add(await CreatePollAsync(organizationId, channelId, Alice, anonymous: true, closesAt: Iso(Time.GetUtcNow().AddMinutes(10))));
        }

        var changeBefore = await ChangeSeqAsync(channelId);
        Time.Advance(TimeSpan.FromHours(1));

        var counts = await Task.WhenAll(RunAsync(NewJob(batchSize: 5)), RunAsync(NewJob(batchSize: 5)));

        counts.Sum().Should().Be(12);
        var versions = new List<long>();
        foreach (var poll in polls)
        {
            versions.Add(await VersionAsync(poll));
        }

        versions.Should().OnlyHaveUniqueItems("no number is given twice");
        versions.Order().Should().Equal(Enumerable.Range(1, 12).Select(offset => changeBefore + offset));
        (await ChangeSeqAsync(channelId)).Should().Be(changeBefore + 12);
        var events = (await ClosedEventsAsync(organizationId)).Select(payload => System.Text.Json.JsonDocument.Parse(payload).RootElement.GetProperty("message_id").GetGuid());
        events.Should().BeEquivalentTo(polls);
    }

    [Fact]
    public async Task PollCloseJob_WithPollsOfTwoOrganizations_WritesEachEventInItsOwnOrganizationAsync()
    {
        await ClearOpenAsync();
        var (orgA, channelA) = await PollChannelAsync();
        var (orgB, channelB) = await PollChannelAsync();
        var closes = Iso(Time.GetUtcNow().AddMinutes(10));
        var pollA = await CreatePollAsync(orgA, channelA, Alice, anonymous: true, closesAt: closes);
        var pollB = await CreatePollAsync(orgB, channelB, Alice, anonymous: true, closesAt: closes);
        Time.Advance(TimeSpan.FromHours(1));

        (await RunAsync(NewJob())).Should().Be(2);

        var eventsA = (await ClosedEventsAsync(orgA)).Select(payload => System.Text.Json.JsonDocument.Parse(payload).RootElement);
        eventsA.Should().ContainSingle().Which.GetProperty("message_id").GetGuid().Should().Be(pollA);
        var eventsB = (await ClosedEventsAsync(orgB)).Select(payload => System.Text.Json.JsonDocument.Parse(payload).RootElement);
        eventsB.Should().ContainSingle().Which.GetProperty("message_id").GetGuid().Should().Be(pollB);
        eventsB.Single().GetProperty("org_id").GetGuid().Should().Be(orgB);
    }

    [Fact]
    public async Task Consumer_ForAPollTheJobClosed_PublishesPollChangedOnceAndForAnApiCloseNothingTwiceAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var byJob = await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(Time.GetUtcNow().AddMinutes(10)));
        var byApi = await CreatePollAsync(organizationId, channelId, Alice);
        using (var close = await ClosePollAsync(organizationId, byApi, Alice))
        {
            close.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        Publisher.Polls.Count(item => item.MessageId == byApi).Should().Be(1, "the API announced its own close");
        Time.Advance(TimeSpan.FromHours(1));
        (await RunAsync(NewJob())).Should().Be(1);

        var closedEvent = IntegrationEventSerializer.Deserialize<PollClosed>((await ClosedEventsAsync(organizationId)).Single())!;
        var first = await DeliverAsync<PollClosed, PollClosedHandler>(closedEvent);
        var again = await DeliverAsync<PollClosed, PollClosedHandler>(closedEvent);

        first.Should().BeTrue();
        again.Should().BeFalse("the same message delivered twice is skipped by the inbox and announces nothing twice");
        var version = await VersionAsync(byJob);
        var announced = Publisher.Polls.Where(item => item.MessageId == byJob).Should().ContainSingle().Which;
        announced.VersionSeq.Should().Be(version);
        announced.ChangeSeq.Should().Be(version);
        announced.ConversationId.Should().Be(channelId);
        announced.OrgId.Should().Be(organizationId);
        announced.Epoch.Should().Be(TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture));
        Publisher.Polls.Count(item => item.MessageId == byApi).Should().Be(1, "the job never touched the poll the API closed, and no event was written for it");
    }

    [Fact]
    public async Task MeasureBacklog_CountsDuePollsAndFindsTheEarliestEndAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var first = Time.GetUtcNow().AddMinutes(10);
        await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(first));
        await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(first.AddMinutes(5)));
        await CreatePollAsync(organizationId, channelId, Alice);
        await using var connection = await OpenMaintenanceAsync();
        (await NewJob().MeasureBacklogAsync(connection, CancellationToken)).Count.Should().Be(0);

        Time.Advance(TimeSpan.FromMinutes(20));
        var backlog = await NewJob().MeasureBacklogAsync(connection, CancellationToken);

        backlog.Count.Should().Be(2);
        backlog.OldestDue.Should().BeCloseTo(first, TimeSpan.FromMilliseconds(1));
        Time.Advance(TimeSpan.FromDays(31));
        (await NewJob().MeasureBacklogAsync(connection, CancellationToken)).Count.Should().Be(3);
    }

    [Fact]
    public async Task PollCloseJob_WhenAConversationRowIsHeld_LeavesItsPollsOpenWithoutWaitingAndClosesThemOnTheNextRunAsync()
    {
        await ClearOpenAsync();
        var (orgA, channelA) = await PollChannelAsync();
        var (orgB, channelB) = await PollChannelAsync();
        var closes = Iso(Time.GetUtcNow().AddMinutes(10));
        var held = await CreatePollAsync(orgA, channelA, Alice, anonymous: true, closesAt: closes);
        var free = await CreatePollAsync(orgB, channelB, Alice, anonymous: true, closesAt: closes);
        await VoteOkAsync(orgA, held, Alice, 1);
        Time.Advance(TimeSpan.FromHours(1));

        await using (var holder = new NpgsqlConnection(Database.SuperuserConnectionString))
        {
            await holder.OpenAsync(CancellationToken);
            await using var transaction = await holder.BeginTransactionAsync(CancellationToken);
            await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM messaging.conversations WHERE id = $1 FOR UPDATE", holder, transaction))
            {
                lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = channelA });
                await lockRow.ExecuteScalarAsync(CancellationToken);
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            var closedWhileHeld = await RunAsync(NewJob());
            watch.Stop();

            closedWhileHeld.Should().Be(1, "the poll of the free conversation closes");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "the job never waits for a conversation the API holds");
            (await QuerySingleAsync("SELECT closed_at IS NULL FROM messaging.polls WHERE message_id = $1", held)).Should().Equal(true);
            (await CountAsync("poll_votes", held)).Should().Be(1, "nothing of the held conversation's poll was touched");
            (await QuerySingleAsync("SELECT closed_at IS NOT NULL FROM messaging.polls WHERE message_id = $1", free)).Should().Equal(true);
            await transaction.RollbackAsync(CancellationToken);
        }

        (await RunAsync(NewJob())).Should().Be(1);
        (await QuerySingleAsync("SELECT closed_at IS NOT NULL FROM messaging.polls WHERE message_id = $1", held)).Should().Equal(true);
        (await CountAsync("poll_votes", held)).Should().Be(0);
    }

    [Fact]
    public async Task PollCloseJob_WhileVotesOnAnotherPollOfTheSameConversationRun_NeverDeadlocksAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        var due = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true, closesAt: Iso(Time.GetUtcNow().AddMinutes(10)));
        var other = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true);
        Time.Advance(TimeSpan.FromHours(1));

        var votes = Task.Run(async () =>
        {
            for (var n = 0; n < 12; n++)
            {
                using var response = await VoteAsync(organizationId, other, n % 2 == 0 ? Alice : Bob, 1 + (n % 3));
                response.StatusCode.Should().Be(HttpStatusCode.OK);
            }
        }, CancellationToken);
        var jobs = Task.Run(async () =>
        {
            for (var n = 0; n < 6; n++)
            {
                await RunAsync(NewJob());
            }
        }, CancellationToken);

        var both = Task.WhenAll(votes, jobs);
        (await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(60), CancellationToken))).Should().BeSameAs(both, "no deadlock: both finish");
        await both;

        await RunAsync(NewJob());
        (await QuerySingleAsync("SELECT closed_at IS NOT NULL FROM messaging.polls WHERE message_id = $1", due)).Should().Equal(true);
        (await QuerySingleAsync("SELECT closed_at IS NULL FROM messaging.polls WHERE message_id = $1", other)).Should().Equal(true);
        var versions = new List<long> { await VersionAsync(due), await VersionAsync(other) };
        versions.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Consumer_WhenTheEpochIsNotConfirmed_ThrowsSoTheDeliveryIsRetriedAsync()
    {
        await ClearOpenAsync();
        var (organizationId, channelId) = await PollChannelAsync();
        await CreatePollAsync(organizationId, channelId, Alice, closesAt: Iso(Time.GetUtcNow().AddMinutes(10)));
        Time.Advance(TimeSpan.FromHours(1));
        (await RunAsync(NewJob())).Should().Be(1);
        var closedEvent = IntegrationEventSerializer.Deserialize<PollClosed>((await ClosedEventsAsync(organizationId)).Single())!;
        CellEpoch.Epoch = null;

        var run = () => DeliverAsync<PollClosed, PollClosedHandler>(closedEvent);

        await run.Should().ThrowAsync<InvalidOperationException>();
        Publisher.Polls.Should().NotContain(item => item.MessageId == closedEvent.MessageId);
        CellEpoch.Epoch = TestCellEpoch.Initial;
        (await DeliverAsync<PollClosed, PollClosedHandler>(closedEvent)).Should().BeTrue("the failed delivery left no inbox row");
        Publisher.Polls.Should().ContainSingle(item => item.MessageId == closedEvent.MessageId);
    }

    private static string Iso(DateTimeOffset time) => time.ToString("O", CultureInfo.InvariantCulture);

    // The tests of this class share one database and the job works across organizations: leave no open poll of an earlier test behind.
    private Task ClearOpenAsync() => ExecuteAsync("UPDATE messaging.polls SET closed_at = coalesce(closes_at, created_at) WHERE closed_at IS NULL");

    private Task<long> ChangeSeqAsync(Guid conversationId) =>
        QuerySingleAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", conversationId).ContinueWith(task => (long)task.Result[0]!, TaskScheduler.Default);

    private PollCloseJob NewJob(int batchSize = PollCloseJob.DefaultBatchSize) => new(Time, new UuidV7IdGenerator(Time), NullLogger<PollCloseJob>.Instance, batchSize);

    // One run: batches until one is not full, each in its own transaction like the runner.
    private async Task<int> RunAsync(PollCloseJob job)
    {
        await using var connection = await OpenMaintenanceAsync();
        var total = 0;
        int handled;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
            await transaction.CommitAsync(CancellationToken);
            total += handled;
        }
        while (handled == job.BatchSize);

        return total;
    }

    private async Task<NpgsqlConnection> OpenMaintenanceAsync()
    {
        var connection = new NpgsqlConnection(Database.MaintenanceConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }

    [SuppressMessage("Security", "CA2100", Justification = "Constant statement.")]
    private async Task<IReadOnlyList<byte[]>> ClosedEventsAsync(Guid organizationId)
    {
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT payload FROM messaging.outbox WHERE org_id = $1 AND event_type = $2 ORDER BY id", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = PollClosed.EventType });
        var payloads = new List<byte[]>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            payloads.Add(reader.GetFieldValue<byte[]>(0));
        }

        return payloads;
    }
}
