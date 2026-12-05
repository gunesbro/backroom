using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The reminder job and its consumer (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"; docs/adr/0006 and 0010): due rows are
/// claimed once in bounded batches as the maintenance role, one <c>messaging.reminder-due.v1</c> event each (ids only); the feed writer's handler checks
/// access again and writes the <c>reminder_due</c> row and the <c>messaging.activity-added.v1</c> event, or drops the reminder silently.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedReminderJobTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    [Fact]
    public async Task Job_ClaimsOnlyDueRemindersOnceAndWritesOneEventEachWithIdsOnlyAsync()
    {
        await ClearDueAsync();
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var due1 = await SaveWithReminderAsync(organizationId, channelId, "secret words one", TimeSpan.FromMinutes(5));
        var due2 = await SaveWithReminderAsync(organizationId, channelId, "secret words two", TimeSpan.FromMinutes(6));
        var later = await SaveWithReminderAsync(organizationId, channelId, "secret words three", TimeSpan.FromDays(2));
        var job = NewJob();
        _time.Advance(TimeSpan.FromMinutes(10));

        var first = await RunAsync(job);
        var second = await RunAsync(job);

        first.Should().Be(2);
        second.Should().Be(0, "a claimed row is not claimed again");
        (await RowAsync(organizationId, bobId, due1))!.RemindedAt.Should().NotBeNull();
        (await RowAsync(organizationId, bobId, due2))!.RemindedAt.Should().NotBeNull();
        (await RowAsync(organizationId, bobId, later))!.RemindedAt.Should().BeNull();
        var payloads = await OutboxPayloadsAsync(organizationId, ReminderDue.EventType);
        payloads.Should().HaveCount(2);
        var text = string.Concat(payloads.Select(payload => Encoding.UTF8.GetString(payload)));
        text.Should().NotContain("secret words", "events carry ids only");
        text.Should().Contain(bobId.ToString()).And.Contain(due1.ToString()).And.Contain(due2.ToString()).And.NotContain(later.ToString());
    }

    [Fact]
    public async Task Job_WithMoreDueRowsThanABatch_WorksInBoundedBatchesAsync()
    {
        await ClearDueAsync();
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        for (var n = 0; n < 5; n++)
        {
            await SaveWithReminderAsync(organizationId, channelId, "m" + n, TimeSpan.FromMinutes(5 + n));
        }

        _time.Advance(TimeSpan.FromMinutes(30));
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
    }

    [Fact]
    public async Task Job_TwoWorkersAtOnce_ClaimEveryRowExactlyOnceAsync()
    {
        await ClearDueAsync();
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var ids = new List<Guid>();
        for (var n = 0; n < 12; n++)
        {
            ids.Add(await SaveWithReminderAsync(organizationId, channelId, "m" + n, TimeSpan.FromMinutes(5)));
        }

        _time.Advance(TimeSpan.FromMinutes(10));
        var counts = await Task.WhenAll(RunAsync(NewJob(batchSize: 5)), RunAsync(NewJob(batchSize: 5)));

        counts.Sum().Should().Be(12);
        var events = (await OutboxPayloadsAsync(organizationId, ReminderDue.EventType)).Select(payload => System.Text.Json.JsonDocument.Parse(payload).RootElement.GetProperty("message_id").GetGuid());
        events.Should().BeEquivalentTo(ids);
    }

    [Fact]
    public async Task Job_WithTheSavedFlagOrTheFeedFlagOff_ClaimsNothingAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var due = await SaveWithReminderAsync(organizationId, channelId, "hello", TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(10));

        var savedOff = await RunAsync(NewJob(saved: false));
        var feedOff = await RunAsync(NewJob(feed: false));

        savedOff.Should().Be(0);
        feedOff.Should().Be(0);
        (await RowAsync(organizationId, bobId, due))!.RemindedAt.Should().BeNull("the reminder waits");
        await using var connection = await OpenMaintenanceAsync();
        (await NewJob(feed: false).MeasureBacklogAsync(connection, CancellationToken)).Count.Should().Be(0);
        (await NewJob().MeasureBacklogAsync(connection, CancellationToken)).Count.Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Handler_ReadableMessage_WritesTheFeedRowAndTheActivityEventWithIdsOnlyAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SaveWithReminderAsync(organizationId, channelId, "secret words", TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());

        var ran = await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);
        var again = await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        ran.Should().Be(1);
        again.Should().Be(0, "a redelivery writes nothing twice");
        var row = (await FeedAsync(organizationId, bobId)).Should().ContainSingle().Which;
        row.Kind.Should().Be(ActivityKinds.ReminderDue);
        row.ConversationId.Should().Be(channelId);
        row.MessageId.Should().Be(messageId);
        row.ActorAccountId.Should().Be(bobId);
        var activity = (await ActivityEventsAsync(organizationId)).Should().ContainSingle(entry => entry["kind"]!.GetValue<string>() == ActivityKinds.ReminderDue).Which;
        activity["account_ids"]!.AsArray().Select(account => account!.GetValue<Guid>()).Should().Equal(bobId);
        activity.ToJsonString().Should().NotContain("secret words");
        Publisher.Activity.Should().ContainSingle(payload => payload.AccountId == bobId && payload.Kind == ActivityKinds.ReminderDue);
        (await RowAsync(organizationId, bobId, messageId))!.RemindedAt.Should().NotBeNull("the saved entry stays; the reminder has fired");
    }

    [Fact]
    public async Task Handler_ReminderOfAThreadReply_NamesTheParentConversationAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var root = await SendIdAsync(organizationId, channelId, Alice, "root");
        var reply = (await ReplyInThreadAsync(organizationId, channelId, root, Alice, "[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"a reply\"}]}]"))["message"]!["id"]!.GetValue<Guid>();
        await SaveAsync(organizationId, reply, Bob, new { remindAt = In(TimeSpan.FromMinutes(5)) });
        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());

        await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        var row = (await FeedAsync(organizationId, bobId)).Should().ContainSingle().Which;
        row.ConversationId.Should().Be(channelId);
        row.MessageId.Should().Be(reply);
    }

    [Fact]
    public async Task Handler_MessageNoLongerReadable_DropsTheReminderSilentlyAsync()
    {
        var (organizationId, _, _, bobId) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bobId);
        var secret = await SendIdAsync(organizationId, privateId, Alice, "secret text");
        await SaveAsync(organizationId, secret, Bob, new { remindAt = In(TimeSpan.FromMinutes(5)) });
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bobId}", Alice, null))
        {
        }

        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());
        await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bobId)).Should().NotContain(row => row.Kind == ActivityKinds.ReminderDue);
        (await ActivityEventsAsync(organizationId)).Should().NotContain(entry => entry["kind"]!.GetValue<string>() == ActivityKinds.ReminderDue, "no notification for it either");
        Publisher.Activity.Should().NotContain(payload => payload.Kind == ActivityKinds.ReminderDue);
        (await RowAsync(organizationId, bobId, secret)).Should().Be(new SavedRow(null, null), "the reminder is gone; the entry stays saved");
    }

    [Fact]
    public async Task Handler_ReminderClearedReplacedOrUnsavedAfterTheClaim_WritesNothingAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var cleared = await SaveWithReminderAsync(organizationId, channelId, "cleared", TimeSpan.FromMinutes(5));
        var replaced = await SaveWithReminderAsync(organizationId, channelId, "replaced", TimeSpan.FromMinutes(5));
        var unsaved = await SaveWithReminderAsync(organizationId, channelId, "unsaved", TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());

        await SaveAsync(organizationId, cleared, Bob, new { remindAt = (string?)null });
        await SaveAsync(organizationId, replaced, Bob, new { remindAt = In(TimeSpan.FromDays(1)) });
        using (await DeleteSavedAsync(organizationId, unsaved, Bob))
        {
        }

        await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bobId)).Should().BeEmpty();
        (await RowAsync(organizationId, bobId, replaced))!.RemindAt.Should().NotBeNull("the new reminder is untouched by the old claim");
        (await RowAsync(organizationId, bobId, replaced))!.RemindedAt.Should().BeNull();
    }

    [Fact]
    public async Task Handler_StaleEventAfterTheReminderWasSetAndClaimedAgain_WritesOneRowAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SaveWithReminderAsync(organizationId, channelId, "twice", TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());
        using (var response = await PutSavedAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromMinutes(5)) }))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());

        await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bobId)).Should().ContainSingle(row => row.Kind == ActivityKinds.ReminderDue, "the first claim's event is stale");
    }

    [Fact]
    public async Task Handler_MessageDeletedAfterTheClaim_WritesNothingAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SaveWithReminderAsync(organizationId, channelId, "doomed", TimeSpan.FromMinutes(5));
        _time.Advance(TimeSpan.FromMinutes(10));
        await RunAsync(NewJob());
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null))
        {
        }

        await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bobId)).Should().BeEmpty();
    }

    [Fact]
    public async Task MaintenanceRole_ReadsOnlyIdsAndTheReminderTimesOfSavedItemsAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        string[] allowed =
        [
            "SELECT org_id, account_id, message_id, remind_at, reminded_at FROM messaging.saved_items LIMIT 1",
        ];
        string[] forbidden =
        [
            "SELECT created_at FROM messaging.saved_items LIMIT 1",
            "SELECT text FROM messaging.messages LIMIT 1",
            "SELECT 1 FROM messaging.conversation_members LIMIT 1",
            "SELECT payload FROM messaging.outbox LIMIT 1",
            "UPDATE messaging.saved_items SET remind_at = now()",
            "DELETE FROM messaging.saved_items",
        ];
        foreach (var sql in allowed)
        {
#pragma warning disable CA2100 // Constant statements of this test.
            await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
            await command.ExecuteScalarAsync(CancellationToken);
        }

        foreach (var sql in forbidden)
        {
            var run = async () =>
            {
#pragma warning disable CA2100 // Constant statements of this test.
                await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
                await command.ExecuteScalarAsync(CancellationToken);
            };
            (await run.Should().ThrowAsync<PostgresException>(sql)).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sql);
        }
    }

    // The tests of this class share one database and the job works across organizations: leave no due row of an earlier test behind.
    private Task ClearDueAsync() => ExecuteAsync("UPDATE messaging.saved_items SET reminded_at = now() WHERE remind_at IS NOT NULL AND reminded_at IS NULL");

    private async Task<Guid> SaveWithReminderAsync(Guid organizationId, Guid channelId, string text, TimeSpan after)
    {
        var id = await SendIdAsync(organizationId, channelId, Alice, text);
        using var response = await PutSavedAsync(organizationId, id, Bob, new { remindAt = In(after) });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return id;
    }

    private ReminderDueJob NewJob(bool saved = true, bool feed = true, int batchSize = 500) =>
        new(new SavedItemsFeature(saved), new ActivityFeed(feed), _time, new UuidV7IdGenerator(_time), NullLogger<ReminderDueJob>.Instance, batchSize);

    // One run: batches until one is not full, each in its own transaction like the runner.
    private async Task<int> RunAsync(ReminderDueJob job)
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
}
