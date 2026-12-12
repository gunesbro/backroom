using System.Diagnostics;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The saved list (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)") on a person at the limit: 5,000 saved messages in 200
/// conversations of 50 messages each, a third of them private channels the person is not in (left out by the access filter), a tenth with a pending
/// reminder. Every statement runs as the application role under row-level security, like a request; no plan may read <c>messages</c> or
/// <c>saved_items</c> sequentially, and the timings are written to the test output and reported in the PR.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedListQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private const int Conversations = 200;
    private const int MessagesPerConversation = 50;
    private const int PageSize = 51;
    private const int Runs = 30;

    [Fact]
    public async Task List_OnAPersonAtTheLimit_StaysBoundedAndOnIndexesAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var writer = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedAsync(organizationId, writer, reader);

        var report = new StringBuilder();
        foreach (var (name, sql, first, deep) in new[]
        {
            ("saved tab, first page", MessageStore.ListSavedSql, (DateTimeOffset.MaxValue, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")), false),
            ("saved tab, deep page", MessageStore.ListSavedSql, (DateTimeOffset.UtcNow.AddHours(-40), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")), true),
            ("reminders tab, first page", MessageStore.ListRemindersSql, (DateTimeOffset.MinValue, Guid.Empty), false),
            ("saved tab, first page, plan limit", MessageStore.ListSavedLimitedSql, (DateTimeOffset.MaxValue, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")), false),
            ("reminders tab, first page, plan limit", MessageStore.ListRemindersLimitedSql, (DateTimeOffset.MinValue, Guid.Empty), false),
        })
        {
            var (plan, rows) = await RunAsync(organizationId, reader, sql, first.Item1, first.Item2, explain: true);
            plan.Should().NotContain("Seq Scan on messages", name);
            plan.Should().NotContain("Seq Scan on saved_items", name);
            plan.Should().NotContain("Seq Scan on conversation_members", name);
            // Bounded work: the messages are read by primary key, at most once per saved item of the person (5,000 by the cap) in each place.
            var lookups = System.Text.RegularExpressions.Regex.Matches(plan, @"messages_pkey on messages m [^\n]*loops=(\d+)")
                .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            lookups.Should().NotBeEmpty(name).And.OnlyContain(count => count <= 5_000, name);
            var timings = new List<double>();
            for (var run = 0; run < Runs; run++)
            {
                var watch = Stopwatch.StartNew();
                (_, rows) = await RunAsync(organizationId, reader, sql, first.Item1, first.Item2, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
            }

            rows.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(PageSize);
            if (!deep)
            {
                rows.Should().Be(PageSize, name);
            }

            timings.Sort();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{name}: p50 {timings[Runs / 2]:F2} ms, p95 {timings[(Runs * 95 / 100) - 1]:F2} ms, max {timings[^1]:F2} ms"));
            timings[(Runs * 95 / 100) - 1].Should().BeLessThan(500, name);
            TestContext.Current.TestOutputHelper?.WriteLine(name + Environment.NewLine + plan);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    /// <summary>
    /// The worst case under a 14-day plan limit: the person is at the 5,000-item cap and nine in ten saved messages are older than the window, so the walk passes
    /// many hidden rows. The boundary is probed once per distinct conversation of the saved items (never per row walked).
    /// </summary>
    [Fact]
    public async Task List_UnderAPlanLimitWithMostItemsHidden_ProbesOncePerConversationAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var writer = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedAsync(organizationId, writer, reader, mostlyHidden: true);

        var report = new StringBuilder();
        foreach (var (name, sql, cursorAt, cursorId) in new[]
        {
            ("saved tab, plan limit, 9 in 10 hidden", MessageStore.ListSavedLimitedSql, DateTimeOffset.MaxValue, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")),
            ("reminders tab, plan limit, 9 in 10 hidden", MessageStore.ListRemindersLimitedSql, DateTimeOffset.MinValue, Guid.Empty),
        })
        {
            var (plan, _) = await RunAsync(organizationId, reader, sql, cursorAt, cursorId, explain: true);
            plan.Should().NotContain("Seq Scan on messages", name);
            var probes = System.Text.RegularExpressions.Regex.Matches(plan, @"messages_conversation_created_idx[^\n]*loops=(\d+)")
                .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            probes.Should().NotBeEmpty(name).And.OnlyContain(count => count <= Conversations, $"{name}: one probe per distinct conversation at most");
            var timings = new List<double>();
            for (var run = 0; run < Runs; run++)
            {
                var watch = Stopwatch.StartNew();
                await RunAsync(organizationId, reader, sql, cursorAt, cursorId, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
            }

            timings.Sort();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{name}: p50 {timings[Runs / 2]:F2} ms, p95 {timings[(Runs * 95 / 100) - 1]:F2} ms, max {timings[^1]:F2} ms"));
            timings[(Runs * 95 / 100) - 1].Should().BeLessThan(500, name);
            TestContext.Current.TestOutputHelper?.WriteLine(name + Environment.NewLine + plan);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    private async Task<(string Plan, int Rows)> RunAsync(Guid organizationId, Guid reader, string sql, DateTimeOffset cursorAt, Guid cursorId, bool explain)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        if (explain)
        {
            // The plan is checked for its index path and bounded lookups, not for the planner's scan choice: on the small test table, shared by the whole
            // suite and analyzed while other tests write to it, a sequential scan can cost less than 5,000 key lookups, which it never does on a real
            // table. The timings run with the planner's own choice.
            await using var noSeqScan = new NpgsqlCommand("SET LOCAL enable_seqscan = off", connection, transaction);
            await noSeqScan.ExecuteNonQueryAsync(CancellationToken);
        }

        var statement = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + sql : sql;
#pragma warning disable CA2100 // The statements are the store's constants.
        await using var command = new NpgsqlCommand(statement, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = reader });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = cursorAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = cursorId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        if (sql.Contains("bnd.map", StringComparison.Ordinal))
        {
            // The plan-limit variants: a 14-day window (docs/contracts/phase-2.md, "Server details (step 20, history boundary)").
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow.AddDays(-14) });
        }

        var plan = new StringBuilder();
        var rows = 0;
        await using (var result = await command.ExecuteReaderAsync(CancellationToken))
        {
            while (await result.ReadAsync(CancellationToken))
            {
                if (explain)
                {
                    plan.AppendLine(result.GetString(0));
                }
                else
                {
                    rows++;
                }
            }
        }

        await transaction.RollbackAsync(CancellationToken);
        return (plan.ToString(), rows);
    }

    private async Task SeedAsync(Guid organizationId, Guid writer, Guid reader, bool mostlyHidden = false)
    {
        // Two thirds are public channels (readable by everyone), one third private channels the reader is not a member of.
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            SELECT gen_random_uuid(), $1, CASE WHEN i % 3 = 0 THEN 'private_channel' ELSE 'public_channel' END, 'c' || i, 'c' || i,
                $2, now() - interval '1 day', 2, $4, $4, now() - make_interval(mins => i)
            FROM generate_series(1, $3) AS i
            """,
            organizationId, writer, Conversations, (long)MessagesPerConversation);
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, c.id, $2, 'member', now() - interval '1 day', 0, $2 FROM messaging.conversations c WHERE c.org_id = $1
            UNION ALL
            SELECT $1, c.id, $3, 'member', now() - interval '1 day', 0, $2 FROM messaging.conversations c WHERE c.org_id = $1 AND c.kind = 'public_channel'
            """,
            organizationId, writer, reader);
        // A busy cell: 1,000 other people in every conversation, so that a membership probe has to use its index to stay cheap.
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, c.id, gen_random_uuid(), 'member', now() - interval '1 day', 0, $2 FROM messaging.conversations c CROSS JOIN generate_series(1, 1000) WHERE c.org_id = $1
            """,
            organizationId, writer);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, c.id, n, n, $2, gen_random_uuid(), 'seeded',
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, CASE WHEN $4 THEN now() - make_interval(days => 60 - n) ELSE now() - interval '1 day' END
            FROM messaging.conversations c CROSS JOIN generate_series(1, $3) AS n
            WHERE c.org_id = $1
            """,
            organizationId, writer, MessagesPerConversation, mostlyHidden);
        // 5,000 saved: every message of the 100 first conversations by id order, saved a minute apart; a tenth with a pending reminder.
        await ExecuteAsync(
            """
            INSERT INTO messaging.saved_items (org_id, account_id, message_id, remind_at, created_at)
            SELECT $1, $2, m.id, CASE WHEN n % 10 = 0 THEN now() + make_interval(mins => n::int) END, now() - make_interval(mins => n::int)
            FROM (SELECT id, row_number() OVER (ORDER BY id) AS n FROM messaging.messages WHERE org_id = $1 LIMIT 5000) m
            """,
            organizationId, reader);
        // Other people's saved items, so the person's own are a small part of the table as in a real organization (the plan-limit statements read all
        // of the person's items for their conversations and must do it on the index).
        await ExecuteAsync(
            """
            INSERT INTO messaging.saved_items (org_id, account_id, message_id, created_at)
            SELECT $1, a.id, m.id, now() - interval '1 hour'
            FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, 6)) a CROSS JOIN messaging.messages m
            WHERE m.org_id = $1
            """,
            organizationId);
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");
        await ExecuteAsync("ANALYZE messaging.saved_items");
    }
}
