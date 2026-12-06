using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Npgsql;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Privacy rules of scheduled messages and the off-hours check (docs/contracts/phase-2.md, "Server details (step 18)"; CLAUDE.md, "Privacy rules"): only the author sees or
/// changes a scheduled message, no role changes that, content never reaches events, feed rows, live events or logs, and the time zone of a person is never
/// part of an answer.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class ScheduledPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    private const string Marker = "Quiet-Draft-Marker";

    [Fact]
    public async Task ScheduledMessage_OfAnotherPerson_IsUnreachableThroughEveryRouteIncludingForOwnerAndAdminAsync()
    {
        // Alice owns the organization, Bob is an admin; the draft is a third person's.
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var author = await AddSilentMemberAsync(organizationId);
        await ExecuteAsync("INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_seq, added_by, joined_at) SELECT org_id, id, $2, 'member', 0, $2, now() FROM messaging.conversations WHERE id = $1", channelId, author);
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, now() + interval '2 days', 'pending', now(), now())
            """,
            organizationId, id, author, channelId, Marker);

        foreach (var username in new[] { Alice, Bob })
        {
            (await ListedIdsAsync(organizationId, username)).Should().BeEmpty();
            using var get = await GetAsync($"/api/v1/orgs/{organizationId}/scheduled-messages/{id}", username);
            using var patch = await PatchScheduledAsync(organizationId, id, username, new { text = "hijacked" });
            using var delete = await DeleteScheduledAsync(organizationId, id, username);
            using var sendNow = await SendNowScheduledAsync(organizationId, id, username);
            using var unknown = await GetAsync($"/api/v1/orgs/{organizationId}/scheduled-messages/{Guid.NewGuid()}", username);
            foreach (var response in new[] { get, patch, delete, sendNow })
            {
                response.StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await ErrorCodeAsync(response)).Should().Be("messaging.scheduled_not_found");
                (await response.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain(Marker);
            }

            (await ErrorCodeAsync(unknown)).Should().Be("messaging.scheduled_not_found");
        }

        (await QuerySingleAsync("SELECT text FROM messaging.scheduled_messages WHERE id = $1", id))[0].Should().Be(Marker);
        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
    }

    [Fact]
    public async Task ScheduledMessage_WithoutAToken_IsRefusedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, Marker, TimeSpan.FromHours(1)))["id"]!.GetValue<Guid>();

        using var list = await ListScheduledAsync(organizationId, null);
        using var create = await ScheduleAsync(organizationId, null, new { conversationId = channelId, text = "x", sendAt = At(TimeSpan.FromHours(1)) });
        using var delete = await DeleteScheduledAsync(organizationId, id, null);

        list.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        create.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        delete.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ScheduledMessage_InAnotherOrganization_IsUnreachableAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Alice, channelId, Marker, TimeSpan.FromHours(1)))["id"]!.GetValue<Guid>();
        var otherOrganization = await ProvisionForAsync(Alice);

        using var get = await GetAsync($"/api/v1/orgs/{otherOrganization}/scheduled-messages/{id}", Alice);
        using var patch = await PatchScheduledAsync(otherOrganization, id, Alice, new { text = "moved" });

        get.StatusCode.Should().Be(HttpStatusCode.NotFound);
        patch.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ListedIdsAsync(otherOrganization, Alice)).Should().BeEmpty();
    }

    [Fact]
    public async Task Content_NeverReachesEventsFeedRowsLiveEventsOrLogsAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var failing = (await ScheduledAsync(organizationId, Bob, channelId, Marker, TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        await ScheduledAsync(organizationId, Alice, channelId, Marker + "-sent", TimeSpan.FromMinutes(2));
        await LoseAccessAsync(failing);

        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);

        (await StoredStateAsync(failing)).Status.Should().Be("failed");
        var due = string.Concat((await OutboxPayloadsAsync(organizationId, "messaging.scheduled-message-due.v1")).Select(System.Text.Encoding.UTF8.GetString));
        due.Should().NotContain(Marker);
        (await ActivityEventsAsync(organizationId)).Select(payload => payload.ToJsonString()).Should().NotContain(text => text.Contains(Marker, StringComparison.Ordinal));
        (await FeedAsync(organizationId, bob)).Should().Contain(row => row.Kind == "scheduled_failed");
        Publisher.ScheduledChanges.Should().OnlyContain(change => change.OrgId == organizationId && (change.AccountId == alice || change.AccountId == bob));
        Logs.Entries.Should().NotContain(entry => entry.Contains(Marker, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ScheduledChanged_GoesOnlyToTheAuthorsAccountAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var before = Publisher.ScheduledChanges.Count;

        await ScheduledAsync(organizationId, Bob, channelId, Marker, TimeSpan.FromHours(1));

        var events = Publisher.ScheduledChanges.Skip(before).ToList();
        events.Should().ContainSingle().Which.AccountId.Should().Be(bob);
        events[0].AccountId.Should().NotBe(alice);
    }

    [Fact]
    public async Task RecipientHours_ForAPersonOutsideTheConversation_IsTheSameNotFoundAsAnUnknownOneAsync()
    {
        // Alice owns the organization, Bob is an admin who is not in the DM between Alice and a third person.
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var other = await AddNamedMemberAsync(organizationId, "Other");
        var dm = await DmAsync(organizationId, Alice, other);
        Zones.Set(other, "Europe/Istanbul");
        var bob = await AccountAsync(Bob);

        using var outsider = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{dm}/recipient-hours", Bob);
        using var channel = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{channelId}/recipient-hours", Alice);
        using var unknown = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{Guid.NewGuid()}/recipient-hours", Alice);
        using var anonymous = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{dm}/recipient-hours", null);

        foreach (var response in new[] { outsider, channel, unknown })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.conversation_not_found");
            (await response.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("Istanbul").And.NotContain(other.ToString());
        }

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _ = bob;
    }

    [Fact]
    public async Task RecipientHours_NeverReturnsATimeZoneOrAnythingElseThanTheFourFieldsAsync()
    {
        var (organizationId, _, alice, bob) = await ChannelWithBobAsync();
        var dm = await DmAsync(organizationId, Alice, bob);
        Zones.Set(bob, "Europe/Istanbul");
        Time.SetUtcNow(new DateTimeOffset(2026, 12, 10, 20, 30, 0, TimeSpan.Zero));

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{dm}/recipient-hours", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var text = await response.Content.ReadAsStringAsync(CancellationToken);
        text.Should().NotContain("Istanbul").And.NotContainEquivalentOf("zone").And.NotContain("+03").And.NotContain(alice.ToString());
        var item = System.Text.Json.Nodes.JsonNode.Parse(text)!["items"]![0]!.AsObject();
        item.Select(pair => pair.Key).Should().BeEquivalentTo("accountId", "outsideHours", "localTime", "nextStart");
    }

    [Fact]
    public async Task MaintenanceRole_CanReadNoContentOrPersonColumnOfScheduledMessagesAndTouchesTheOutboxOnlyThroughTheFunctionAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        string[] forbidden =
        [
            "SELECT text FROM messaging.scheduled_messages LIMIT 1",
            "SELECT blocks FROM messaging.scheduled_messages LIMIT 1",
            "SELECT account_id FROM messaging.scheduled_messages LIMIT 1",
            "SELECT conversation_id FROM messaging.scheduled_messages LIMIT 1",
            "SELECT thread_root_message_id FROM messaging.scheduled_messages LIMIT 1",
            "SELECT reply_to_message_id FROM messaging.scheduled_messages LIMIT 1",
            "SELECT * FROM messaging.scheduled_messages LIMIT 1",
            "SELECT 1 FROM messaging.outbox LIMIT 1",
            "UPDATE messaging.outbox SET published_at = now()",
            "DELETE FROM messaging.outbox",
            "INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at) VALUES (gen_random_uuid(), gen_random_uuid(), 'x', decode('00', 'hex'), now())",
            "UPDATE messaging.scheduled_messages SET text = 'x'",
        ];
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

        // The only function of the module the role may run, and nobody else (PUBLIC included) may.
        (await QuerySingleAsync(
            """
            SELECT string_agg(p.proname, ',' ORDER BY p.proname) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'messaging' AND has_function_privilege('backroom_maintenance', p.oid, 'EXECUTE')
            """))[0].Should().Be("enqueue_poll_closed,enqueue_reminder_due,enqueue_scheduled_due", "the one function of each job, nothing else");
        (await QuerySingleAsync(
            """
            SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'messaging' AND p.proname = 'enqueue_scheduled_due'
                AND (has_function_privilege('backroom_app', p.oid, 'EXECUTE') OR has_function_privilege('backroom_relay', p.oid, 'EXECUTE')
                    OR NOT p.prosecdef OR NOT (p.proconfig::text ILIKE '%search_path=pg_catalog, pg_temp%'))
            """))[0].Should().Be(0L);
    }


    private async Task<int> EnqueueAsync(Guid organizationId, Guid scheduledId, bool gaveUp, DateTimeOffset at, Guid? eventId = null)
    {
        await using var connection = await OpenMaintenanceAsync();
        await using var command = new NpgsqlCommand("SELECT messaging.enqueue_scheduled_due($1, $2, $3, $4, $5)", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [eventId ?? Guid.CreateVersion7()] });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [organizationId] });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [scheduledId] });
        command.Parameters.Add(new NpgsqlParameter<bool[]> { TypedValue = [gaveUp] });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = at });
        return (int)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private Task<Guid> InsertDraftAsync(Guid organizationId, Guid channelId, Guid account, string state)
    {
        var id = Guid.CreateVersion7();
        return ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, failure_code, failed_at, claimed_until, created_at, updated_at)
            VALUES ($1, $2, $3, $4, 'draft', now() - interval '1 minute',
                CASE WHEN $5 = 'failed' THEN 'failed' ELSE 'pending' END,
                CASE WHEN $5 = 'failed' THEN 'delivery_failed' END,
                CASE WHEN $5 = 'failed' THEN '2030-01-01T00:00:00Z'::timestamptz END,
                CASE WHEN $5 = 'claimed' THEN now() + interval '5 minutes' END, now(), now())
            """,
            organizationId, id, account, channelId, state).ContinueWith(_ => id, TaskScheduler.Default);
    }

    [Fact]
    public async Task EnqueueFunction_WritesOnlyTheFixedEventTypeWithAnIdsOnlyPayloadForAClaimedDraftAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var claimed = await InsertDraftAsync(organizationId, channelId, alice, "claimed");
        var eventId = Guid.CreateVersion7();

        (await EnqueueAsync(organizationId, claimed, false, DateTimeOffset.UtcNow, eventId)).Should().Be(1);

        var row = await QuerySingleAsync("SELECT event_type, convert_from(payload, 'UTF8') FROM messaging.outbox WHERE id = $1", eventId);
        row[0].Should().Be("messaging.scheduled-message-due.v1");
        System.Text.Json.Nodes.JsonNode.Parse((string)row[1]!)!.AsObject().Select(pair => pair.Key)
            .Should().BeEquivalentTo("event_id", "org_id", "occurred_at", "scheduled_id", "gave_up");

        // Mismatched arrays are refused, so nothing half-written stays.
        await using var connection = await OpenMaintenanceAsync();
        var mismatched = async () =>
        {
            await using var bad = new NpgsqlCommand("SELECT messaging.enqueue_scheduled_due($1, $2, $3, $4, now())", connection);
            bad.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7(), Guid.CreateVersion7()] });
            bad.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [organizationId] });
            bad.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [claimed] });
            bad.Parameters.Add(new NpgsqlParameter<bool[]> { TypedValue = [false] });
            await bad.ExecuteScalarAsync(CancellationToken);
        };
        await mismatched.Should().ThrowAsync<PostgresException>();
    }

    [Fact]
    public async Task EnqueueFunction_WithForgedIdsOrAStateTheJobDidNotCreate_WritesNothingAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var unclaimed = await InsertDraftAsync(organizationId, channelId, alice, "pending");
        var failed = await InsertDraftAsync(organizationId, channelId, alice, "failed");
        var claimed = await InsertDraftAsync(organizationId, channelId, alice, "claimed");
        var now = DateTimeOffset.UtcNow;

        (await EnqueueAsync(organizationId, Guid.CreateVersion7(), false, now)).Should().Be(0, "an unknown draft");
        (await EnqueueAsync(Guid.CreateVersion7(), claimed, false, now)).Should().Be(0, "another organization");
        (await EnqueueAsync(organizationId, unclaimed, false, now)).Should().Be(0, "a pending draft the job has not claimed");
        (await EnqueueAsync(organizationId, claimed, true, now)).Should().Be(0, "a gave-up event for a draft that is not failed");
        (await EnqueueAsync(organizationId, unclaimed, true, now)).Should().Be(0, "a gave-up event for a pending draft");
        (await EnqueueAsync(organizationId, failed, true, now)).Should().Be(0, "a gave-up event with another time than the one it failed at");
        (await EnqueueAsync(organizationId, failed, false, now)).Should().Be(0, "a normal event for a failed draft");
        (await EnqueueAsync(organizationId, failed, true, DateTimeOffset.Parse("2030-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture))).Should().Be(1);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.outbox WHERE org_id = $1 AND event_type = 'messaging.scheduled-message-due.v1'", organizationId))[0].Should().Be(1L);
    }

    [Fact]
    public async Task Consumer_WithAForgedOrStaleDueEvent_DoesNothingAndNeverWritesAFeedRowAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var unclaimed = await InsertDraftAsync(organizationId, channelId, alice, "pending");
        var failed = await InsertDraftAsync(organizationId, channelId, alice, "failed");
        var now = Time.GetUtcNow();

        await DeliverAsync<Backroom.Modules.Messaging.Contracts.ScheduledMessageDue, Backroom.Modules.Messaging.Application.Scheduled.ScheduledMessageDueHandler>(
            new Backroom.Modules.Messaging.Contracts.ScheduledMessageDue(Guid.CreateVersion7(), organizationId, now, unclaimed, false));
        await DeliverAsync<Backroom.Modules.Messaging.Contracts.ScheduledMessageDue, Backroom.Modules.Messaging.Application.Scheduled.ScheduledMessageDueHandler>(
            new Backroom.Modules.Messaging.Contracts.ScheduledMessageDue(Guid.CreateVersion7(), organizationId, now, unclaimed, true));
        await DeliverAsync<Backroom.Modules.Messaging.Contracts.ScheduledMessageDue, Backroom.Modules.Messaging.Application.Scheduled.ScheduledMessageDueHandler>(
            new Backroom.Modules.Messaging.Contracts.ScheduledMessageDue(Guid.CreateVersion7(), organizationId, now, failed, true));

        (await MessagesOfAsync(organizationId, channelId, Alice)).Should().BeEmpty();
        (await StoredStateAsync(unclaimed)).Status.Should().Be("pending");
        (await FeedAsync(organizationId, alice)).Should().BeEmpty();
        Publisher.ScheduledChanges.Should().NotContain(change => change.ScheduledId == unclaimed || change.ScheduledId == failed);
    }
}
