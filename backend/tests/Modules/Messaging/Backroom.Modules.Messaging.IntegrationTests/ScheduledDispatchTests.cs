using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Scheduled;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The worker side of scheduled messages (docs/contracts/phase-2.md, "Server details (step 18)"): the dispatch job claims due rows as the maintenance role and writes
/// ids-only events, the consumer sends the message as its author through the regular send path, a refusal fails the draft with a feed row, retention erases failed drafts.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ScheduledDispatchTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    [Fact]
    public async Task Dispatch_WhenDue_SendsTheMessageAsItsAuthorAndErasesTheDraftAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "Sent-At-Last", TimeSpan.FromMinutes(5)))["id"]!.GetValue<Guid>();

        (await DispatchAsync()).Should().Be(0); // not due yet
        Time.Advance(TimeSpan.FromMinutes(6));
        var before = Publisher.ScheduledChanges.Count;
        await RunDueAsync(organizationId);

        var messages = await MessagesOfAsync(organizationId, channelId, Bob);
        messages.Should().ContainSingle();
        messages[0]["text"]!.GetValue<string>().Should().Be("Sent-At-Last");
        messages[0]["authorAccountId"]!.GetValue<Guid>().Should().Be(alice);
        messages[0]["clientMessageId"]!.GetValue<Guid>().Should().Be(id); // stable: derived from the row
        (await CountRowsAsync(id)).Should().Be(0);
        (await ListedIdsAsync(organizationId, Alice)).Should().BeEmpty();
        Publisher.ScheduledChanges.Skip(before).Should().ContainSingle(change => change.ScheduledId == id && change.AccountId == alice);
        Publisher.Messages.Should().Contain(message => message.ConversationId == channelId);
    }

    [Fact]
    public async Task Dispatch_ThatRunsTwice_ClaimsARowOnceUntilItsLeaseEndsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await ScheduledAsync(organizationId, Alice, channelId, "once", TimeSpan.FromMinutes(2));
        Time.Advance(TimeSpan.FromMinutes(3));

        var first = await DispatchAsync();
        var second = await DispatchAsync();
        Time.Advance(ScheduledDispatchJob.Lease + TimeSpan.FromSeconds(1));
        var afterLease = await DispatchAsync();

        first.Should().Be(1);
        second.Should().Be(0);
        afterLease.Should().Be(1);
        // Two events were written, the second for a row that was never sent; the consumer sends exactly one message.
        (await DeliverDueAsync(organizationId)).Should().Be(2);
        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().ContainSingle();
    }

    [Fact]
    public async Task Consumer_WhenTheEventIsDeliveredAgainWithANewId_SendsNothingTwiceAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "idempotent", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);

        // A lost acknowledgement: the worker claims again after a crash that left the row, here simulated by putting an identical row back.
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            SELECT $1, $2, account_id, conversation_id, 'idempotent', now(), 'pending', now(), now()
            FROM (SELECT author_account_id AS account_id, conversation_id FROM messaging.messages WHERE client_message_id = $2) m
            """,
            organizationId, id);
        await DispatchAsync();
        await DeliverDueAsync(organizationId);

        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().ContainSingle();
        (await CountRowsAsync(id)).Should().Be(0);
    }

    [Fact]
    public async Task Dispatch_SendsAThreadReplyAndAlsoToTheChannelAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Bob, "root"))["id"]!.GetValue<Guid>();
        using var created = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, threadRootMessageId = root, alsoSendToChannel = true, text = "Thread-Answer", sendAt = At(TimeSpan.FromMinutes(2)) });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        Time.Advance(TimeSpan.FromMinutes(3));

        await RunDueAsync(organizationId);

        var messages = await MessagesOfAsync(organizationId, channelId, Bob);
        messages.Should().Contain(message => message["kind"]!.GetValue<string>() == "thread_broadcast");
        messages.Single(message => message["id"]!.GetValue<Guid>() == root)["thread"]!["replyCount"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task Dispatch_SendsAQuotedReplyAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var quoted = (await SendMessageAsync(organizationId, channelId, Bob, "quote me"))["id"]!.GetValue<Guid>();
        using var created = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, replyToMessageId = quoted, text = "answer", sendAt = At(TimeSpan.FromMinutes(2)) });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        Time.Advance(TimeSpan.FromMinutes(3));

        await RunDueAsync(organizationId);

        (await MessagesOfAsync(organizationId, channelId, Bob)).Single(message => message["text"]!.GetValue<string>() == "answer")["replyTo"]!["messageId"]!
            .GetValue<Guid>().Should().Be(quoted);
    }

    [Fact]
    public async Task Consumer_WhenTheAuthorLeftTheConversation_FailsTheDraftAndWritesAFeedRowAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Bob, channelId, "Never-Sent-Marker", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        Time.Advance(TimeSpan.FromMinutes(3));
        var before = Publisher.ScheduledChanges.Count;
        await RunDueAsync(organizationId);

        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
        (await StoredStateAsync(id)).Should().Be(("failed", "not_a_member"));
        using var list = await ListScheduledAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]![0]!;
        item["status"]!.GetValue<string>().Should().Be("failed");
        item["failureCode"]!.GetValue<string>().Should().Be("not_a_member");
        item["text"]!.GetValue<string>().Should().Be("Never-Sent-Marker"); // kept for the author, 7 days
        var feed = await FeedAsync(organizationId, bob);
        feed.Should().ContainSingle(row => row.Kind == "scheduled_failed" && row.ConversationId == channelId && row.MessageId == id);
        Publisher.ScheduledChanges.Skip(before).Should().ContainSingle(change => change.ScheduledId == id && change.AccountId == bob);
    }

    [Fact]
    public async Task Consumer_WhenTheConversationWasArchived_FailsTheDraftWithoutLeavingTraceOfASendAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "late", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);

        (await StoredStateAsync(id)).Should().Be(("failed", "conversation_archived"));
        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
        (await QuerySingleAsync("SELECT last_message_seq FROM messaging.conversations WHERE id = $1", channelId))[0].Should().Be(0L);
    }

    [Fact]
    public async Task Consumer_WhenTheThreadRootWasDeleted_FailsTheDraftAndUndoesWhatTheSendWroteAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Bob, "root"))["id"]!.GetValue<Guid>();
        using var created = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, threadRootMessageId = root, text = "reply", sendAt = At(TimeSpan.FromMinutes(2)) });
        var id = (await ReadJsonAsync(created))["id"]!.GetValue<Guid>();
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{root}", Bob, null))
        {
        }

        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);

        (await StoredStateAsync(id)).Status.Should().Be("failed");
        // No thread was left behind by the refused reply.
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE kind = 'thread' AND org_id = $1", organizationId))[0].Should().Be(0L);
    }

    [Fact]
    public async Task Consumer_WhenTheAuthorIsNoLongerAnOrganizationMember_FailsTheDraftAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Bob, channelId, "gone", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        await ExecuteAsync("UPDATE organization.members SET status = 'removed' WHERE org_id = $1 AND account_id = $2", organizationId, bob);
        Time.Advance(TimeSpan.FromMinutes(3));

        await RunDueAsync(organizationId);

        (await StoredStateAsync(id)).Should().Be(("failed", "not_an_organization_member"));
        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
        _ = alice;
    }

    [Fact]
    public async Task Consumer_WhenTheTimeWasMovedMeanwhile_LeavesTheDraftPendingAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "moved", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        Time.Advance(TimeSpan.FromMinutes(3));
        await DispatchAsync(); // claimed, event written
        using (await PatchScheduledAsync(organizationId, id, Alice, new { sendAt = At(TimeSpan.FromHours(4)) }))
        {
        }

        await DeliverDueAsync(organizationId);

        (await StoredStateAsync(id)).Status.Should().Be("pending");
        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
        (await QuerySingleAsync("SELECT claimed_until IS NULL FROM messaging.scheduled_messages WHERE id = $1", id))[0].Should().Be(true);
    }

    [Fact]
    public async Task Dispatch_WhenARowRunsOutOfAttempts_FailsItAsDeliveryFailedAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "poison", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        Time.Advance(TimeSpan.FromMinutes(3));

        for (var attempt = 0; attempt <= ScheduledDispatchJob.MaxAttempts; attempt++)
        {
            (await DispatchAsync()).Should().Be(1);
            Time.Advance(ScheduledDispatchJob.Lease + TimeSpan.FromSeconds(1));
        }

        (await StoredStateAsync(id)).Should().Be(("failed", "delivery_failed"));
        (await DispatchAsync()).Should().Be(0);

        // Like any failure: the author gets the feed row and the live event, and the draft stays for the retention period.
        var before = Publisher.ScheduledChanges.Count;
        await DeliverDueAsync(organizationId);
        (await FeedAsync(organizationId, alice)).Should().ContainSingle(row => row.Kind == "scheduled_failed" && row.ConversationId == channelId && row.MessageId == id);
        Publisher.ScheduledChanges.Skip(before).Should().ContainSingle(change => change.ScheduledId == id && change.AccountId == alice);
    }

    [Fact]
    public async Task Dispatch_HandlesDueRowsInBoundedBatchesOldestFirstAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            SELECT $1, gen_random_uuid(), $2, $3, 'n' || n, $4::timestamptz - make_interval(mins => n), 'pending', now(), now() FROM generate_series(1, 7) AS n
            """,
            organizationId, alice, channelId, Time.GetUtcNow());

        var batches = new List<int> { await DispatchAsync(3), await DispatchAsync(3), await DispatchAsync(3), await DispatchAsync(3) };

        batches.Should().Equal(3, 3, 1, 0);
        (await OutboxPayloadsAsync(organizationId, ScheduledMessageDue.EventType)).Should().HaveCount(7);
    }

    [Fact]
    public async Task Dispatch_RunningTwiceAtOnce_NeverClaimsARowTwiceAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            SELECT $1, gen_random_uuid(), $2, $3, 'n' || n, $4::timestamptz - make_interval(mins => n), 'pending', now(), now() FROM generate_series(1, 8) AS n
            """,
            organizationId, alice, channelId, Time.GetUtcNow());
        var first = new ScheduledDispatchJob(Time, Microsoft.Extensions.Logging.Abstractions.NullLogger<ScheduledDispatchJob>.Instance, 5);
        await using var connection = await OpenMaintenanceAsync();
        await using var open = await connection.BeginTransactionAsync(CancellationToken);

        // The first worker's batch is not committed yet: its rows are locked, so a second worker takes the others and waits for nothing.
        var held = await first.RunBatchAsync(connection, open, CancellationToken);
        var second = await DispatchAsync(5);
        await open.CommitAsync(CancellationToken);

        held.Should().Be(5);
        second.Should().Be(3);
        (await OutboxPayloadsAsync(organizationId, ScheduledMessageDue.EventType)).Should().HaveCount(8);
        (await DispatchAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DueEvent_CarriesIdsOnlyAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await ScheduledAsync(organizationId, Alice, channelId, "Secret-Draft-Marker", TimeSpan.FromMinutes(2));
        Time.Advance(TimeSpan.FromMinutes(3));
        await DispatchAsync();

        var payloads = await OutboxPayloadsAsync(organizationId, ScheduledMessageDue.EventType);

        var json = System.Text.Encoding.UTF8.GetString(payloads.Single());
        json.Should().NotContain("Secret-Draft-Marker");
        JsonNode.Parse(json)!.AsObject().Select(pair => pair.Key).Should().BeEquivalentTo("event_id", "org_id", "occurred_at", "scheduled_id", "gave_up");
    }

    [Fact]
    public async Task SendNow_SendsAtOnceAndAnswersARefusalLikeASendAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, "Now-Please", TimeSpan.FromDays(3)))["id"]!.GetValue<Guid>();
        var refused = (await ScheduledAsync(organizationId, Alice, channelId, "Refused", TimeSpan.FromDays(3)))["id"]!.GetValue<Guid>();

        using var sent = await SendNowScheduledAsync(organizationId, id, Alice);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        using var archived = await SendNowScheduledAsync(organizationId, refused, Alice);

        sent.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(sent))["conversationId"]!.GetValue<Guid>().Should().Be(channelId);
        (await CountRowsAsync(id)).Should().Be(0);
        (await MessagesOfAsync(organizationId, channelId, Bob)).Should().ContainSingle(message => message["text"]!.GetValue<string>() == "Now-Please");
        archived.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await StoredStateAsync(refused)).Status.Should().Be("pending"); // untouched
    }

    [Fact]
    public async Task SendNow_OfAFailedDraft_RetriesItAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Bob, channelId, "retry", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);
        (await StoredStateAsync(id)).Status.Should().Be("failed");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        using var retry = await SendNowScheduledAsync(organizationId, id, Bob);

        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountRowsAsync(id)).Should().Be(0);
        _ = bob;
    }

    [Fact]
    public async Task Update_OfAFailedDraftWithANewTime_MakesItPendingAgainAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Bob, channelId, "again", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);

        using var contentOnly = await PatchScheduledAsync(organizationId, id, Bob, new { text = "edited" });
        (await ReadJsonAsync(contentOnly))["status"]!.GetValue<string>().Should().Be("failed");
        using var rescheduled = await PatchScheduledAsync(organizationId, id, Bob, new { sendAt = At(TimeSpan.FromHours(1)) });

        var body = await ReadJsonAsync(rescheduled);
        body["status"]!.GetValue<string>().Should().Be("pending");
        body["failureCode"].Should().BeNull();
        (await StoredStateAsync(id)).Should().Be(("pending", null));
    }

    [Fact]
    public async Task Retention_DeletesFailedDraftsAfterSevenDaysWithTheirContentAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var old = Guid.CreateVersion7();
        var recent = Guid.CreateVersion7();
        var pending = Guid.CreateVersion7();
        foreach (var (rowId, status, failedAt) in new[]
        {
            (old, "failed", (DateTimeOffset?)Time.GetUtcNow().AddDays(-7).AddMinutes(-1)),
            (recent, "failed", Time.GetUtcNow().AddDays(-6)),
            (pending, "pending", null),
        })
        {
            await ExecuteAsync(
                """
                INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, failure_code, failed_at, created_at, updated_at)
                VALUES ($1, $2, $3, $4, 'x', $5, $6, CASE WHEN $6 = 'failed' THEN 'conversation_archived' END, $7, now(), now())
                """,
                organizationId, rowId, alice, channelId, Time.GetUtcNow().AddDays(30), status, (object?)failedAt ?? DBNull.Value);
        }

        var deleted = await RetentionAsync();

        deleted.Should().Be(1);
        (await CountRowsAsync(old)).Should().Be(0);
        (await CountRowsAsync(recent)).Should().Be(1);
        (await CountRowsAsync(pending)).Should().Be(1);
    }

    [Fact]
    public async Task DueQuery_UsesThePartialIndexOnPendingRowsAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            SELECT $1, gen_random_uuid(), $2, $3, 'x', now() + make_interval(mins => n), 'pending', now(), now() FROM generate_series(1, 20000) AS n
            """,
            organizationId, alice, channelId);
        await ExecuteAsync("ANALYZE messaging.scheduled_messages");

        var plan = await ExplainAsync(
            "SELECT org_id, id FROM messaging.scheduled_messages WHERE status = 'pending' AND send_at <= now() + interval '10 minutes' AND (claimed_until IS NULL OR claimed_until <= now()) ORDER BY send_at LIMIT 100 FOR UPDATE SKIP LOCKED");
        var listPlan = await ExplainAsync(
            $"SELECT id FROM messaging.scheduled_messages WHERE org_id = '{organizationId}' AND account_id = '{alice}' AND (send_at, id) > (now(), '{Guid.Empty}') ORDER BY send_at, id LIMIT 51");

        plan.Should().Contain("scheduled_messages_due_idx").And.NotContain("Seq Scan");
        listPlan.Should().Contain("scheduled_messages_account_idx").And.NotContain("Seq Scan");
        await ExecuteAsync("DELETE FROM messaging.scheduled_messages WHERE org_id = $1", organizationId);
    }

    private async Task<string> ExplainAsync(string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
#pragma warning disable CA2100 // The SQL comes from the tests.
        await using var command = new Npgsql.NpgsqlCommand("EXPLAIN " + sql, connection);
#pragma warning restore CA2100
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        var lines = new List<string>();
        while (await reader.ReadAsync(CancellationToken))
        {
            lines.Add(reader.GetString(0));
        }

        return string.Join('\n', lines);
    }
}
