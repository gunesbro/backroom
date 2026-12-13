using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The Links tab's and the Files tab's visibility statements on a busy conversation (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): 60,000 messages with
/// links (two thirds with one, a third with three) in the conversation, a plan limit that hides nine in ten of them, and noise in other conversations. Every statement
/// runs as the application role under row-level security, like a request, on analyzed tables; the plan must walk <c>message_links_conversation_idx</c>, read no
/// table sequentially and stay bounded by the page, and the timings are written to the test output and reported in the PR.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class LinkTabQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak), IAsyncLifetime
{
    private const int Messages = 60_000;
    private const int PageSize = 51;
    private const int Runs = 30;

    private readonly List<Guid> _seededOrganizations = [];

    /// <summary>The seeded messages (this organization's and the noise organizations') are not the other tests' business: other plan tests and jobs read every row of the shared database, so they are deleted when the test ends (links and attachments go with their messages).</summary>
    public new async ValueTask DisposeAsync()
    {
        if (_seededOrganizations.Count > 0)
        {
            await ExecuteAsync("DELETE FROM messaging.messages WHERE org_id = ANY($1) OR text = 'noise'", _seededOrganizations.ToArray());
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task Links_OnABusyConversation_WalkTheIndexAndStayBoundedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var conversationId = await CreateChannelAsync(organizationId, Alice, "busy");
        var author = await AccountAsync(Alice);
        _seededOrganizations.Add(organizationId);
        await SeedAsync(organizationId, conversationId, author);
        var report = new StringBuilder();
        var visibleFromSeq = 54_000L;
        // The plan's moment is when message 54,000 was sent; the floor keeps the hour of slack below it.
        var floor = DateTimeOffset.UtcNow.AddMinutes(-(Messages - visibleFromSeq)).AddHours(-1);

        foreach (var (name, cursorAt, cursorId, position, seq, lower, lastPage) in new[]
        {
            ("first page", DateTimeOffset.MaxValue, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), 0, 0L, DateTimeOffset.MinValue, false),
            ("deep page", DateTimeOffset.UtcNow.AddMinutes(-30_000), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), 0, 0L, DateTimeOffset.MinValue, false),
            ("inside a message", DateTimeOffset.UtcNow.AddMinutes(-100), Guid.Empty, 1, 0L, DateTimeOffset.MinValue, false),
            ("first page, plan limit", DateTimeOffset.MaxValue, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), 0, visibleFromSeq, floor, false),
            ("last visible page, plan limit", DateTimeOffset.UtcNow.AddMinutes(-(Messages - visibleFromSeq) + 3), Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), 0, visibleFromSeq, floor, true),
        })
        {
            var (plan, _) = await RunAsync(organizationId, conversationId, cursorAt, cursorId, position, seq, lower, explain: true);
            TestContext.Current.TestOutputHelper?.WriteLine(name + Environment.NewLine + plan);
            plan.Should().Contain("message_links_conversation_idx", name);
            plan.Should().NotContain("Seq Scan on message_links", name);
            plan.Should().NotContain("Seq Scan on messages", name);
            plan.Should().NotContain("Gather", name).And.NotContain("Sort", name).And.NotContain("Hash", name);
            plan.Should().NotContain("Parallel", name);
            // Bounded work: the message is read by primary key once per link row the walk looks at, and the walk stops at the page (plus the rows the plan limit drops).
            var lookups = Regex.Matches(plan, @"messages_pkey on messages mm [^\n]*loops=(\d+)").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            lookups.Should().NotBeEmpty(name).And.OnlyContain(count => count <= PageSize + 100, name);
            var removed = Regex.Matches(plan, @"Rows Removed by (?:Join )?Filter: (\d+)").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
            removed.Should().BeLessThan(200, $"{name}: the walk drops few rows, the time floor stops it at the boundary");

            var timings = new List<double>();
            var rows = 0;
            for (var run = 0; run < Runs; run++)
            {
                var watch = Stopwatch.StartNew();
                (_, rows) = await RunAsync(organizationId, conversationId, cursorAt, cursorId, position, seq, lower, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
            }

            if (lastPage)
            {
                rows.Should().BeInRange(1, PageSize - 1, $"{name}: the last visible rows, a short page");
            }
            else
            {
                rows.Should().Be(PageSize, $"{name}: a full page");
            }

            timings.Sort();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{name}: p50 {timings[Runs / 2]:F2} ms, p95 {timings[(Runs * 95 / 100) - 1]:F2} ms, max {timings[^1]:F2} ms, {lookups.Max()} message lookups, {removed} rows removed"));
            timings[(Runs * 95 / 100) - 1].Should().BeLessThan(500, name);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    [Fact]
    public async Task FilterFiles_ForAFullBatchOnABusyConversation_ReadsByTheFileIndexAndProbesOncePerConversationAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var conversationId = await CreateChannelAsync(organizationId, Alice, "busy");
        var author = await AccountAsync(Alice);
        _seededOrganizations.Add(organizationId);
        await SeedAsync(organizationId, conversationId, author);
        // Every third message of the busy conversation carries two files; a batch is the newest 100 file ids and one id nobody carries.
        await ExecuteAsync(
            """
            INSERT INTO messaging.message_attachments (org_id, message_id, file_id, position)
            SELECT m.org_id, m.id, gen_random_uuid(), p FROM messaging.messages m CROSS JOIN generate_series(1, 2) AS p WHERE m.conversation_id = $1 AND m.seq % 3 = 0
            """,
            conversationId);
        var files = new List<Guid>();
        await using (var connection = new NpgsqlConnection(Database.SuperuserConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT a.file_id FROM messaging.message_attachments a JOIN messaging.messages m ON m.id = a.message_id WHERE m.conversation_id = $1 ORDER BY m.seq DESC, a.position LIMIT 100", connection);
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
            await using var reader = await command.ExecuteReaderAsync(CancellationToken);
            while (await reader.ReadAsync(CancellationToken))
            {
                files.Add(reader.GetGuid(0));
            }
        }

        files.Add(Guid.NewGuid());
        var report = new StringBuilder();
        // Twice: first with the statistics of message_attachments and conversations as the bulk load left them (never analyzed: a stale statistic must not matter), then analyzed.
        foreach (var (name, visibleFrom) in new[] { ("no limit", (DateTimeOffset?)null), ("plan limit", DateTimeOffset.UtcNow.AddMinutes(-6000)), ("no limit, analyzed", (DateTimeOffset?)null), ("plan limit, analyzed", DateTimeOffset.UtcNow.AddMinutes(-6000)) })
        {
            if (name.EndsWith("analyzed", StringComparison.Ordinal))
            {
                await ExecuteAsync("VACUUM ANALYZE messaging.message_attachments");
                await ExecuteAsync("VACUUM ANALYZE messaging.conversations");
            }

            var (plan, rows) = await RunFilterAsync(organizationId, conversationId, files, visibleFrom, explain: true);
            plan.Should().Contain("message_attachments_file_key", name);
            plan.Should().NotContain("Seq Scan on message_attachments", name);
            plan.Should().NotContain("Seq Scan on messages", name);
            var probes = Regex.Matches(plan, @"messages_conversation_created_idx[^\n]*loops=(\d+)").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            probes.Should().OnlyContain(count => count <= 1, $"{name}: one boundary probe for the one carrier conversation, however many files the batch has");
            var timings = new List<double>();
            for (var run = 0; run < Runs; run++)
            {
                var watch = Stopwatch.StartNew();
                (_, rows) = await RunFilterAsync(organizationId, conversationId, files, visibleFrom, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
            }

            rows.Should().Be(100, $"{name}: the unknown id is left out, every carried file is listable");
            timings.Sort();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"file filter, 101 ids, {name}: p50 {timings[Runs / 2]:F2} ms, p95 {timings[(Runs * 95 / 100) - 1]:F2} ms, max {timings[^1]:F2} ms"));
            timings[(Runs * 95 / 100) - 1].Should().BeLessThan(500, name);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    private async Task<(string Plan, int Rows)> RunFilterAsync(Guid organizationId, Guid conversationId, IReadOnlyList<Guid> files, DateTimeOffset? visibleFrom, bool explain)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var statement = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + ConversationTabStore.FilterFilesSql : ConversationTabStore.FilterFilesSql;
#pragma warning disable CA2100 // The statement is the store's constant.
        await using var command = new NpgsqlCommand(statement, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. files] });
        command.Parameters.Add(SyncStore.VisibleFromParameter(visibleFrom));
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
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

    private async Task<(string Plan, int Rows)> RunAsync(
        Guid organizationId, Guid conversationId, DateTimeOffset cursorAt, Guid cursorId, int position, long visibleFromSeq, DateTimeOffset floor, bool explain)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var statement = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + ConversationTabStore.ListLinksSql : ConversationTabStore.ListLinksSql;
#pragma warning disable CA2100 // The statement is the store's constant.
        await using var command = new NpgsqlCommand(statement, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = cursorAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = cursorId });
        command.Parameters.Add(new NpgsqlParameter<short> { TypedValue = (short)position });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = visibleFromSeq });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = floor });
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

    private async Task SeedAsync(Guid organizationId, Guid conversationId, Guid author)
    {
        // Message n is Messages - n minutes old, numbered 1 to Messages in time order (seq 1 the oldest), so the plan's number 54,000 hides the oldest 54,000
        // messages and the newest 6,000 stay visible. A second conversation of 20,000 messages shares the tables, so the index must be the way in.
        var other = await CreateChannelAsync(organizationId, Alice, "noise");
        foreach (var (conversation, count) in new[] { (conversationId, Messages), (other, 20_000) })
        {
            await ExecuteAsync(
                """
                INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
                SELECT gen_random_uuid(), $1, $2, n, n, $3, gen_random_uuid(), 'seeded', '[]'::jsonb, now() - make_interval(mins => ($4 - n)::int)
                FROM generate_series(1, $4) AS n
                """,
                organizationId, conversation, author, count);
            await ExecuteAsync(
                """
                INSERT INTO messaging.message_links (org_id, conversation_id, message_id, position, url, host, created_at)
                SELECT m.org_id, m.conversation_id, m.id, p, 'https://host' || (m.seq % 500) || '.example.test/page/' || m.seq || '/' || p, 'host' || (m.seq % 500) || '.example.test', m.created_at
                FROM messaging.messages m CROSS JOIN generate_series(1, 3) AS p
                WHERE m.conversation_id = $1 AND (p = 1 OR m.seq % 3 = 0)
                """,
                conversation);
        }

        // Other organizations share the tables, as in production: 1,000 organizations with a conversation of 50 messages and about 100 links each, spread over the same
        // 50,000 minutes. The statement must reach its rows by the conversation's index, whatever the statistics say of org_id. The inserts skip the foreign keys of the
        // conversations these organizations do not have (session_replication_role, superuser only), which does not matter to the reads.
        await ExecuteAsync(
            """
            DO $$
            BEGIN
                SET LOCAL session_replication_role = replica;
                WITH o AS (SELECT gen_random_uuid() AS org, gen_random_uuid() AS conv FROM generate_series(1, 1000)),
                m AS (
                    INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
                    SELECT gen_random_uuid(), o.org, o.conv, n, n, gen_random_uuid(), gen_random_uuid(), 'noise', '[]'::jsonb, now() - make_interval(mins => n * 1000)
                    FROM o CROSS JOIN generate_series(1, 50) AS n
                    RETURNING id, org_id, conversation_id, seq, created_at)
                INSERT INTO messaging.message_links (org_id, conversation_id, message_id, position, url, host, created_at)
                SELECT m.org_id, m.conversation_id, m.id, p, 'https://noise.example.test/' || m.seq, 'noise.example.test', m.created_at
                FROM m CROSS JOIN generate_series(1, 2) AS p;
            END $$;
            """);
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("VACUUM ANALYZE messaging.message_links");
    }
}
