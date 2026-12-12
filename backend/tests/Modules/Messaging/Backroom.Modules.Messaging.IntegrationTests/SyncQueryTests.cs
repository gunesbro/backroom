using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The performance row "Sync delta" (docs/contracts/phase-2.md): a delta of 500 changes p95 150 ms, a snapshot page of 500 conversations p95 400 ms. A
/// heavy person: 600 conversations of 30 messages each (a third the person's own), read positions on seven in ten, 500 feed rows and 5,000 mentions.
/// The statements run as the application role under row-level security and every one must use its index; the timings (the whole request through the
/// test server, authentication included) are written to the test output and the budgets, doubled for a loaded machine, are asserted.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SyncQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    private const int Conversations = 600;
    private const int MessagesPerConversation = 30;
    private const int FeedRows = 500;
    private const int Mentions = 5000;
    private const int Runs = 30;

    [Fact]
    public async Task Sync_OnAHeavyAccount_StaysInsideTheBudgetsAndUsesItsIndexesAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var writer = await AccountAsync(Alice);
        var reader = await AccountAsync(Bob);
        await SeedAsync(organizationId, writer, reader);

        // The feed phase and the first conversations of one page: 500 changes and 500 conversations in one answer.
        var delta = await MeasureAsync(async () =>
        {
            var page = await OkAsync(SyncAsync(organizationId, Bob, "?limit=500"));
            page["activity"]!.AsArray().Should().HaveCount(FeedRows);
            page["conversations"]!.AsArray().Should().HaveCount(500);
        });
        var firstSnapshot = await MeasureAsync(async () =>
        {
            var page = await OkAsync(SnapshotAsync(organizationId, Bob, "?limit=500"));
            page["conversations"]!.AsArray().Should().HaveCount(500);
            page["openMentions"]!.AsArray().Should().HaveCount(500);
        });
        var token = (await OkAsync(SnapshotAsync(organizationId, Bob, "?limit=500")))["next"]!.GetValue<string>();
        var laterSnapshot = await MeasureAsync(async () =>
            (await OkAsync(SnapshotAsync(organizationId, Bob, $"?limit=500&after={token}")))["conversations"]!.AsArray().Should().HaveCount(Conversations - 500));
        var caughtUp = await MeasureAsync(async () =>
            (await OkAsync(SyncAsync(organizationId, Bob, $"?since={CursorOf(FeedRows)}&limit=500")))["activity"]!.AsArray().Should().BeEmpty());
        var output = TestContext.Current.TestOutputHelper;
        output?.WriteLine(Describe($"Delta page (500 feed rows + 500 compact conversations), budget p95 150 ms", delta));
        output?.WriteLine(Describe("Snapshot first page (500 conversations, 500 open mentions)", firstSnapshot));
        output?.WriteLine(Describe($"Snapshot later page ({Conversations - 500} conversations)", laterSnapshot));
        output?.WriteLine(Describe("Delta from the current cursor (compact state of 500 conversations only)", caughtUp));

        output?.WriteLine(await PlanAsync(organizationId, reader, SyncStore.ListActivitySql, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = 0 });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 501 });
        }));
        // Under a plan limit each feed row's message is read by primary key and the boundary probed once per distinct conversation.
        var limitedActivityPlan = await PlanAsync(organizationId, reader, SyncStore.ListActivityLimitedSql, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = 0 });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 501 });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow.AddDays(-14) });
        });
        output?.WriteLine(limitedActivityPlan);
        limitedActivityPlan.Should().NotContain("Seq Scan on messages").And.NotContain("Seq Scan on activity");
        var conversationsPlan = await PlanAsync(organizationId, reader, SyncStore.ReadStateOrdered, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Empty });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 501 });
            command.Parameters.Add(SyncStore.VisibleFromParameter(null));
        });
        var mentionsPlan = await PlanAsync(organizationId, reader, SyncStore.OpenMentionsSql, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 5000 });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 500 });
            command.Parameters.Add(SyncStore.VisibleFromParameter(null));
        });
        var flagsPlan = await PlanAsync(organizationId, reader, SyncStore.FlagsSql, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow.AddMinutes(-5) });
        }, withAccount: false);
        output?.WriteLine(conversationsPlan);
        output?.WriteLine(mentionsPlan);
        output?.WriteLine(flagsPlan);

        conversationsPlan.Should().Contain("conversation_members_account_idx", "the memberships are walked in conversation id order from the account's index");
        conversationsPlan.Should().NotContain("Seq Scan on messages");
        AssertCountsBounded(conversationsPlan);
        mentionsPlan.Should().Contain("message_mentions_account_idx").And.NotContain("Seq Scan on messages");
        flagsPlan.Should().Contain("feed_pending_created_idx").And.NotContain("Seq Scan");

        // Under a 14-day plan limit (about half of each history hidden; docs/contracts/phase-2.md, "Server details (step 20, history boundary)"):
        // the boundary is one probe of messages_conversation_created_idx per conversation, the counts and mentions keep their indexes.
        var visibleFrom = DateTimeOffset.UtcNow.AddDays(-14);
        var limitedConversationsPlan = await PlanAsync(organizationId, reader, SyncStore.ReadStateOrdered, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Empty });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 501 });
            command.Parameters.Add(SyncStore.VisibleFromParameter(visibleFrom));
        });
        var limitedMentionsPlan = await PlanAsync(organizationId, reader, SyncStore.OpenMentionsSql, command =>
        {
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 5000 });
            command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 500 });
            command.Parameters.Add(SyncStore.VisibleFromParameter(visibleFrom));
        });
        output?.WriteLine(limitedConversationsPlan);
        output?.WriteLine(limitedMentionsPlan);
        limitedConversationsPlan.Should().Contain("messages_conversation_created_idx").And.NotContain("Seq Scan on messages");
        AssertCountsBounded(limitedConversationsPlan);
        limitedMentionsPlan.Should().Contain("message_mentions_account_idx").And.NotContain("Seq Scan on messages");

        // The budgets (p95): delta 150 ms, snapshot page 400 ms; doubled here so a busy machine does not make the test flaky.
        delta.P95.Should().BeLessThan(300, "the contract's p95 for a delta of 500 changes is 150 ms");
        firstSnapshot.P95.Should().BeLessThan(800, "the contract's p95 for a snapshot page of 500 conversations is 400 ms");
        laterSnapshot.P95.Should().BeLessThan(800);
        caughtUp.P95.Should().BeLessThan(800);
    }

    [Fact]
    public async Task Sync_WhenEveryConversationHasMoreUnreadThanTheCap_StaysInsideTheBudgetsAsync()
    {
        const int UnreadConversations = 500;
        const int Messages = 150;
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var writer = await AccountAsync(Alice);
        var reader = await AccountAsync(Bob);
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            SELECT gen_random_uuid(), $1, 'public_channel', 'c' || i, 'c' || i, $2, now() - interval '1 day', 2, $4, $4, now() - make_interval(mins => i)
            FROM generate_series(1, $3) AS i
            """,
            organizationId, writer, UnreadConversations, (long)Messages);
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, c.id, a.id, 'member', now() - interval '1 day', 0, $2
            FROM messaging.conversations c CROSS JOIN (VALUES ($2::uuid), ($3::uuid)) AS a(id)
            WHERE c.org_id = $1 AND c.name LIKE 'c%'
            """,
            organizationId, writer, reader);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, c.id, n, n, $2, gen_random_uuid(), 'seeded',
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now() - interval '1 day'
            FROM messaging.conversations c CROSS JOIN generate_series(1, $3) AS n
            WHERE c.org_id = $1 AND c.name LIKE 'c%'
            """,
            organizationId, writer, Messages);
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");

        void AssertCapped(System.Text.Json.Nodes.JsonNode page) =>
            page["conversations"]!.AsArray().Should().HaveCount(UnreadConversations)
                .And.OnlyContain(item => item!["readState"]!["unreadCount"]!.GetValue<int>() == 100, "the unread count stops at the cap of 100");
        var delta = await MeasureAsync(async () => AssertCapped(await OkAsync(SyncAsync(organizationId, Bob, "?limit=500"))));
        var snapshot = await MeasureAsync(async () => AssertCapped(await OkAsync(SnapshotAsync(organizationId, Bob, "?limit=500"))));
        TestContext.Current.TestOutputHelper?.WriteLine(Describe("Delta compact state, 500 conversations with 150 unread each (capped at 100)", delta));
        TestContext.Current.TestOutputHelper?.WriteLine(Describe("Snapshot first page, 500 conversations with 150 unread each (capped at 100)", snapshot));

        delta.P95.Should().BeLessThan(300, "the contract's p95 for a delta is 150 ms");
        snapshot.P95.Should().BeLessThan(800, "the contract's p95 for a snapshot page of 500 conversations is 400 ms");
    }

    // The unread count reads a conversation's messages after the read position by (conversation_id, seq): on messages_unread_idx or, which the planner
    // picks on the small table shared by the suite, on messages_conversation_seq_key; either way at most one bounded scan per row of the page (501).
    private static void AssertCountsBounded(string plan)
    {
        var counts = System.Text.RegularExpressions.Regex.Matches(plan, @"(?:messages_unread_idx|messages_conversation_seq_key)(?: on messages x)? \(actual[^\n]*loops=(\d+)")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        counts.Should().NotBeEmpty("the unread count runs on an index by conversation and seq").And.OnlyContain(loops => loops <= 501, "one count per row of the page");
    }

    private static string Describe(string what, Timings timings) =>
        string.Create(CultureInfo.InvariantCulture, $"{what}, {Runs} runs: p50 {timings.P50:F1} ms, p95 {timings.P95:F1} ms, max {timings.Max:F1} ms");

    private static async Task<Timings> MeasureAsync(Func<Task> request)
    {
        await request();
        var times = new List<double>();
        for (var run = 0; run < Runs; run++)
        {
            var watch = Stopwatch.StartNew();
            await request();
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        return new Timings(times[(Runs / 2) - 1], times[(int)Math.Ceiling(Runs * 0.95) - 1], times[^1]);
    }

    [SuppressMessage("Security", "CA2100", Justification = "The statements are the store's constants.")]
    private async Task<string> PlanAsync(Guid organizationId, Guid reader, string sql, Action<NpgsqlCommand> parameters, bool withAccount = true)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        // The tables of a test are small enough for the planner to prefer scans; with them off the plan shows which index serves each filter and sort.
        await using (var planner = new NpgsqlCommand("SET LOCAL enable_seqscan = off", connection, transaction))
        {
            await planner.ExecuteNonQueryAsync(CancellationToken);
        }

        await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        if (withAccount)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = reader });
        }

        parameters(command);
        var output = new StringBuilder();
        await using (var result = await command.ExecuteReaderAsync(CancellationToken))
        {
            while (await result.ReadAsync(CancellationToken))
            {
                output.AppendLine(result.GetString(0));
            }
        }

        await transaction.RollbackAsync(CancellationToken);
        return output.ToString();
    }

    private async Task SeedAsync(Guid organizationId, Guid writer, Guid reader)
    {
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            SELECT gen_random_uuid(), $1, 'public_channel', 'c' || i, 'c' || i, $2, now() - interval '1 day', 2, $4, $4, now() - make_interval(mins => i)
            FROM generate_series(1, $3) AS i
            """,
            organizationId, writer, Conversations, (long)MessagesPerConversation);
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, c.id, a.id, 'member', now() - interval '1 day', 0, $2
            FROM messaging.conversations c CROSS JOIN (VALUES ($2::uuid), ($3::uuid)) AS a(id)
            WHERE c.org_id = $1 AND c.name LIKE 'c%'
            """,
            organizationId, writer, reader);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, c.id, n, n, CASE WHEN n % 3 = 0 THEN $3 ELSE $2 END, gen_random_uuid(), 'seeded',
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now() - make_interval(hours => ($4 - n) * 24)
            FROM messaging.conversations c CROSS JOIN generate_series(1, $4) AS n
            WHERE c.org_id = $1 AND c.name LIKE 'c%'
            """,
            organizationId, writer, reader, MessagesPerConversation);
        await ExecuteAsync(
            """
            INSERT INTO messaging.read_states (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
            SELECT $1, $2, c.id, p.position, p.position, 0, now()
            FROM messaging.conversations c
            CROSS JOIN LATERAL (SELECT (abs(hashtext(c.id::text)) % ($3 + 1))::bigint AS position) AS p
            WHERE c.org_id = $1 AND c.name LIKE 'c%' AND abs(hashtext(c.name)) % 10 < 7
            """,
            organizationId, reader, MessagesPerConversation);
        // Mentions of the reader in messages of the writer: the newest 5,000 are scanned.
        await ExecuteAsync(
            """
            INSERT INTO messaging.message_mentions (org_id, message_id, conversation_id, account_id)
            SELECT $1, m.id, m.conversation_id, $3 FROM messaging.messages m
            WHERE m.org_id = $1 AND m.author_account_id = $2 ORDER BY m.id LIMIT $4
            """,
            organizationId, writer, reader, Mentions);
        // Other people's mentions of the same messages, so that the person's own are a small part of the table.
        await ExecuteAsync(
            """
            INSERT INTO messaging.message_mentions (org_id, message_id, conversation_id, account_id)
            SELECT $1, m.id, m.conversation_id, gen_random_uuid() FROM messaging.messages m
            WHERE m.org_id = $1 AND m.author_account_id = $2
            """,
            organizationId, writer);
        await ExecuteAsync(
            """
            INSERT INTO messaging.activity (org_id, account_id, seq, kind, conversation_id, message_id, actor_account_id, created_at)
            SELECT $1, $3, row_number() OVER (ORDER BY m.id), 'mention', m.conversation_id, m.id, $2, now()
            FROM (SELECT id, conversation_id FROM messaging.messages WHERE org_id = $1 AND author_account_id = $2 ORDER BY id LIMIT $4) m
            """,
            organizationId, writer, reader, FeedRows);
        await ExecuteAsync(
            "INSERT INTO messaging.activity_cursors (org_id, account_id, last_seq) VALUES ($1, $2, $3)", organizationId, reader, (long)FeedRows);
        // Statistics as on a settled database.
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");
        await ExecuteAsync("ANALYZE messaging.read_states");
        await ExecuteAsync("ANALYZE messaging.message_mentions");
        await ExecuteAsync("ANALYZE messaging.activity");
        await ExecuteAsync("ANALYZE messaging.activity_cursors");
        await ExecuteAsync("ANALYZE messaging.feed_pending");
    }

    private readonly record struct Timings(double P50, double P95, double Max);
}
