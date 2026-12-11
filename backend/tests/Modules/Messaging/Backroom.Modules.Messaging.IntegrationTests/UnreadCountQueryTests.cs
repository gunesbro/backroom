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
/// The unread count of the conversation list (docs/adr/0011: one <c>LATERAL</c> query per page, capped at 100 per conversation) on a heavy
/// person's data: 1,000 conversations of 150 messages each, a third of them the person's own, read positions spread out. The statement runs
/// as the application role under row-level security, like a request. The plan must read the page's conversations only and count on the
/// partial index from the read position on; the timings are written to the test output (reported in the PR).
/// </summary>
[Collection(CellCollection.Name)]
public sealed class UnreadCountQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private const int Conversations = 1000;
    private const int MessagesPerConversation = 150;
    private const int PageSize = 51;

    [Fact]
    public async Task ListWithReadState_OnAHeavyAccount_CountsOnThePartialIndexForThePageOnlyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedAsync(organizationId, alice, reader);

        var plan = await RunAsync(organizationId, reader, explain: true);
        var timings = new List<double>();
        for (var run = 0; run < 30; run++)
        {
            var watch = Stopwatch.StartNew();
            await RunAsync(organizationId, reader, explain: false);
            timings.Add(watch.Elapsed.TotalMilliseconds);
        }

        timings.Sort();
        TestContext.Current.TestOutputHelper?.WriteLine(plan);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Unread list page ({PageSize - 1} items of {Conversations} memberships, {MessagesPerConversation} messages each), 30 runs: p50 {timings[14]:F2} ms, p95 {timings[28]:F2} ms, max {timings[29]:F2} ms"));

        // The count reads messages_unread_idx from the read position on (seq in the index condition, not a filter over the whole history),
        // once per row of the page. Whether it is an index-only or a bitmap scan depends on the visibility map: recent (unread) messages are
        // often not all-visible yet, so the plan may visit the heap for them.
        AssertCountsOnTheIndexForThePageOnly(plan);

        // The archived list (one in ten conversations here) runs the same statement with the other filter value.
        var archivedPlan = await RunAsync(organizationId, reader, explain: true, archived: true);
        TestContext.Current.TestOutputHelper?.WriteLine(archivedPlan);
        AssertCountsOnTheIndexForThePageOnly(archivedPlan);
    }

    /// <summary>
    /// The same page under a 14-day plan limit (docs/contracts/phase-2.md, "Server details (step 20, history boundary)"): the boundary is one probe of
    /// <c>messages_conversation_created_idx</c> per row of the page, and the count still reads <c>messages_unread_idx</c> from its start on.
    /// </summary>
    [Fact]
    public async Task ListWithReadState_UnderAPlanLimit_ProbesTheBoundaryOncePerRowOfThePageAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedAsync(organizationId, alice, reader);
        var visibleFrom = DateTimeOffset.UtcNow.AddDays(-14);

        var plan = await RunAsync(organizationId, reader, explain: true, visibleFrom: visibleFrom);
        var limited = new List<double>();
        var unlimited = new List<double>();
        for (var run = 0; run < 30; run++)
        {
            var watch = Stopwatch.StartNew();
            await RunAsync(organizationId, reader, explain: false, visibleFrom: visibleFrom);
            limited.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            await RunAsync(organizationId, reader, explain: false);
            unlimited.Add(watch.Elapsed.TotalMilliseconds);
        }

        limited.Sort();
        unlimited.Sort();
        TestContext.Current.TestOutputHelper?.WriteLine(plan);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Unread list page under a plan limit, 30 runs: p50 {limited[14]:F2} ms, p95 {limited[28]:F2} ms; unlimited p50 {unlimited[14]:F2} ms, p95 {unlimited[28]:F2} ms"));

        plan.Should().NotContain("Seq Scan on messages", "neither the probe nor the count reads the whole table");
        var probes = System.Text.RegularExpressions.Regex.Matches(plan, @"messages_conversation_created_idx[^\n]*loops=(\d+)")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        probes.Should().NotBeEmpty("the boundary is a probe of the (conversation_id, created_at) index").And.OnlyContain(count => count <= PageSize);
        var counts = System.Text.RegularExpressions.Regex.Matches(plan, @"(Index Only Scan using|Bitmap Index Scan on) messages_unread_idx[^\n]*loops=(\d+)")
            .Select(match => int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)).ToArray();
        counts.Should().NotBeEmpty("the count uses messages_unread_idx").And.OnlyContain(count => count <= PageSize);
    }

    private static void AssertCountsOnTheIndexForThePageOnly(string plan)
    {
        plan.Should().Contain("Index Cond: ((conversation_id = c.id) AND (seq > ", "the read position bounds the index range");
        plan.Should().NotContain("Seq Scan on messages", "no count reads the whole table");
        var loops = System.Text.RegularExpressions.Regex.Matches(plan, @"(Index Only Scan using|Bitmap Index Scan on) messages_unread_idx[^\n]*loops=(\d+)")
            .Select(match => int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture)).ToArray();
        loops.Should().NotBeEmpty("the count uses messages_unread_idx").And.OnlyContain(count => count <= PageSize, "the count runs once per row of the page, never per membership");
    }

    [SuppressMessage("Security", "CA2100", Justification = "The statement is the store's constant.")]
    private async Task<string> RunAsync(Guid organizationId, Guid reader, bool explain, bool archived = false, DateTimeOffset? visibleFrom = null)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var statement = ConversationListSql.For(new ListShape(archived, true, false, false, null, false, false, false, visibleFrom is not null)).Sql;
        var sql = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + statement : statement;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = reader });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.MaxValue });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        command.Parameters.Add(SyncStore.VisibleFromParameter(visibleFrom));
        var output = new StringBuilder();
        var rows = 0;
        await using (var result = await command.ExecuteReaderAsync(CancellationToken))
        {
            while (await result.ReadAsync(CancellationToken))
            {
                rows++;
                if (explain)
                {
                    output.AppendLine(result.GetString(0));
                }
            }
        }

        if (!explain)
        {
            rows.Should().Be(PageSize);
        }

        await transaction.RollbackAsync(CancellationToken);
        return output.ToString();
    }

    private async Task SeedAsync(Guid organizationId, Guid writer, Guid reader)
    {
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at, archived_at)
            SELECT gen_random_uuid(), $1, 'public_channel', 'c' || i, 'c' || i, $2, now() - interval '1 day', 2, $4, $4, now() - make_interval(mins => i), CASE WHEN i % 10 = 0 THEN now() END
            FROM generate_series(1, $3) AS i
            """,
            organizationId, writer, Conversations, (long)MessagesPerConversation);
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, c.id, a.id, 'member', now() - interval '1 day', 0, $2
            FROM messaging.conversations c CROSS JOIN (VALUES ($2::uuid), ($3::uuid)) AS a(id)
            WHERE c.org_id = $1
            """,
            organizationId, writer, reader);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, c.id, n, n, CASE WHEN n % 3 = 0 THEN $3 ELSE $2 END, gen_random_uuid(), 'seeded',
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now() - make_interval(hours => ($4 - n) * 4)
            FROM messaging.conversations c CROSS JOIN generate_series(1, $4) AS n
            WHERE c.org_id = $1
            """,
            organizationId, writer, reader, MessagesPerConversation);
        // Seven in ten conversations have a read position somewhere in their history; the rest have no row.
        await ExecuteAsync(
            """
            INSERT INTO messaging.read_states (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
            SELECT $1, $2, c.id, p.position, p.position, 0, now()
            FROM messaging.conversations c
            CROSS JOIN LATERAL (SELECT (abs(hashtext(c.id::text)) % ($3 + 1))::bigint AS position) AS p
            WHERE c.org_id = $1 AND abs(hashtext(c.name)) % 10 < 7
            """,
            organizationId, reader, MessagesPerConversation);
        // Statistics as on a settled database.
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");
        await ExecuteAsync("ANALYZE messaging.read_states");
    }
}
