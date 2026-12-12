using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The hot paths of threads (Phase 2 step 12), measured on a test server with real PostgreSQL under row-level security: a reply on a root
/// 150 messages back (with and without "also send to channel"), a page of a thread of 1,000 replies, and the followed threads list of a person
/// who follows 1,000 threads. The timings and the list's plan go to the test output (reported in the PR); the plan must count unread replies
/// on the partial index once per row of the page.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ThreadQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private const int FollowedThreads = 1000;
    private const int PageSize = 51;

    protected override bool ThreadsEnabled => true;

    protected override bool ReadStateEnabled => true;

    [Fact]
    public async Task ReplyAndThreadPage_OnAnOldRootAndALongThread_StayWithinBudgetAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        var rootId = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        await SeedMessagesAsync(organizationId, channelId, await AccountAsync(Alice), 150);

        var replies = await TimeAsync(60, async index =>
        {
            using var response = await ReplyAsync(organizationId, channelId, rootId, $"reply {index}", alsoSendToChannel: false);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        });
        var broadcasts = await TimeAsync(60, async index =>
        {
            using var response = await ReplyAsync(organizationId, channelId, rootId, $"shared {index}", alsoSendToChannel: true);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        });

        var threadId = (Guid)(await QuerySingleAsync("SELECT thread_id FROM messaging.messages WHERE id = $1", rootId))[0]!;
        await SeedMessagesAsync(organizationId, threadId, await AccountAsync(Alice), 1000);
        // Statistics as on a settled database. Without them the planner expects one row from the page's first scan and joins the 1,130 rows to
        // the pins table by a sequential scan per row (measured: 109 ms against 4 ms), which no table of a running server would be left with.
        await ExecuteAsync("ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.pins");
        var pages = await TimeAsync(40, async _ =>
        {
            using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{threadId}/messages?limit=50", Alice);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        });

        Report("Reply (HTTP, root 150 messages back)", replies);
        Report("Reply with also send to channel (HTTP)", broadcasts);
        Report("Thread page of 50 (HTTP, 1,120 replies)", pages);

        // Loose guards against a regression by an order of magnitude (a sequential scan, a lock wait); the numbers above are the report.
        Percentile(replies, 0.95).Should().BeLessThan(100);
        Percentile(pages, 0.95).Should().BeLessThan(100);
    }

    [Fact]
    public async Task FollowedThreads_OfAPersonWhoFollowsAThousand_CountsOnThePartialIndexForThePageOnlyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedThreadsAsync(organizationId, alice, reader);

        var plan = await RunAsync(organizationId, reader, explain: true);
        var timings = new List<double>();
        for (var run = 0; run < 30; run++)
        {
            var watch = Stopwatch.StartNew();
            await RunAsync(organizationId, reader, explain: false);
            timings.Add(watch.Elapsed.TotalMilliseconds);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(plan);
        Report($"Followed threads page ({PageSize - 1} of {FollowedThreads}, 20 replies each, SQL as the application role)", timings);
        plan.Should().NotContain("Seq Scan on messages", "no count reads the whole table");
        // The count reads an index on (conversation_id, seq) from the read position on: the partial messages_unread_idx, or the unique key
        // when the planner prefers it for short threads; either way the read position bounds the range and it runs once per row of the page.
        plan.Should().Contain("Index Cond: ((conversation_id = t.id) AND (seq > ", "the read position bounds the index range");
        var loops = System.Text.RegularExpressions.Regex.Matches(plan, @"(Index Only Scan using|Index Scan using|Bitmap Index Scan on) (messages_unread_idx|messages_conversation_seq_key)[^\n]*loops=(\d+)")
            .Select(match => int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture)).ToArray();
        loops.Should().NotBeEmpty("the count uses an index on (conversation_id, seq)").And.OnlyContain(count => count <= PageSize, "the count runs once per row of the page");
    }

    /// <summary>
    /// The same page under a 14-day plan limit (docs/contracts/phase-2.md, "Server details (step 20, history boundary)"): the thread's boundary and the root's
    /// boundary in its parent are one probe each of messages_conversation_created_idx per row of the page, never per followed thread.
    /// </summary>
    [Fact]
    public async Task FollowedThreads_UnderAPlanLimit_ProbeTheBoundariesForThePageOnlyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedThreadsAsync(organizationId, alice, reader);
        var visibleFrom = DateTimeOffset.UtcNow.AddDays(-14);

        var plan = await RunAsync(organizationId, reader, explain: true, visibleFrom);
        var limited = new List<double>();
        var unlimited = new List<double>();
        for (var run = 0; run < 30; run++)
        {
            var watch = Stopwatch.StartNew();
            await RunAsync(organizationId, reader, explain: false, visibleFrom);
            limited.Add(watch.Elapsed.TotalMilliseconds);
            watch.Restart();
            await RunAsync(organizationId, reader, explain: false);
            unlimited.Add(watch.Elapsed.TotalMilliseconds);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(plan);
        Report($"Followed threads page under a plan limit ({PageSize - 1} of {FollowedThreads})", limited);
        Report($"Followed threads page without a limit, same data ({PageSize - 1} of {FollowedThreads})", unlimited);
        plan.Should().NotContain("Seq Scan on messages");
        var probes = System.Text.RegularExpressions.Regex.Matches(plan, @"messages_conversation_created_idx[^\n]*loops=(\d+)")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
        probes.Should().NotBeEmpty().And.OnlyContain(count => count <= PageSize, "the probes run for the rows of the page only");
    }

    private Task<HttpResponseMessage> ReplyAsync(Guid organizationId, Guid channelId, Guid rootId, string text, bool alsoSendToChannel) =>
        PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{rootId}/replies",
            Alice,
            new { clientMessageId = Guid.NewGuid(), text, alsoSendToChannel });

    private static async Task<List<double>> TimeAsync(int runs, Func<int, Task> work)
    {
        // The first runs warm up connections, the token cache and the plans; they are not counted.
        for (var index = 0; index < 5; index++)
        {
            await work(-index - 1);
        }

        var timings = new List<double>(runs);
        for (var index = 0; index < runs; index++)
        {
            var watch = Stopwatch.StartNew();
            await work(index);
            timings.Add(watch.Elapsed.TotalMilliseconds);
        }

        return timings;
    }

    private static double Percentile(List<double> timings, double share)
    {
        var sorted = timings.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(share * sorted.Length) - 1)];
    }

    private static void Report(string what, List<double> timings) =>
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{what}, {timings.Count} runs: p50 {Percentile(timings, 0.5):F2} ms, p95 {Percentile(timings, 0.95):F2} ms, max {timings.Max():F2} ms"));

    /// <summary>Messages written the way a send writes them (the next change number is the seq).</summary>
    private Task SeedMessagesAsync(Guid organizationId, Guid conversationId, Guid authorAccountId, int count) => ExecuteAsync(
        """
        WITH change AS (
            UPDATE messaging.conversations SET change_seq = change_seq + $4, last_message_seq = change_seq + $4, last_message_at = now()
            WHERE id = $2 RETURNING change_seq - $4 AS first)
        INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
        SELECT gen_random_uuid(), $1, $2, change.first + n, change.first + n, $3, gen_random_uuid(), 'seeded',
            '[{"type":"paragraph","children":[{"type":"text","text":"seeded"}]}]'::jsonb, now()
        FROM change, generate_series(1, $4) AS n
        """,
        organizationId, conversationId, authorAccountId, count);

    // A public channel with 1,000 roots, each with a thread of 20 replies (a third by the reader), all followed by the reader; seven in ten
    // threads have a read position somewhere in their history.
    private async Task SeedThreadsAsync(Guid organizationId, Guid writer, Guid reader)
    {
        var channelId = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            VALUES ($1, $2, 'public_channel', 'busy', 'busy', $3, now() - interval '1 day', 1, $4, $4, now())
            """,
            channelId, organizationId, writer, (long)FollowedThreads);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, $2, n, n, $3, gen_random_uuid(), 'root', '[{"type":"paragraph","children":[{"type":"text","text":"root"}]}]'::jsonb, now() - make_interval(hours => ($4 - n)::int)
            FROM generate_series(1, $4) AS n
            """,
            organizationId, channelId, writer, FollowedThreads);
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, parent_conversation_id, root_message_id, created_by, created_at, change_seq, last_message_seq, last_message_at)
            SELECT gen_random_uuid(), $1, 'thread', $2, m.id, $3, now() - interval '1 day', 20, 20, now() - make_interval(mins => m.seq::int)
            FROM messaging.messages m WHERE m.conversation_id = $2
            """,
            organizationId, channelId, writer);
        await ExecuteAsync(
            """
            UPDATE messaging.messages m SET thread_id = t.id, reply_count = 20, last_reply_at = t.last_message_at
            FROM messaging.conversations t WHERE t.parent_conversation_id = $1 AND t.root_message_id = m.id
            """,
            channelId);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, t.id, n, n, CASE WHEN n % 3 = 0 THEN $3 ELSE $2 END, gen_random_uuid(), 'reply',
                '[{"type":"paragraph","children":[{"type":"text","text":"reply"}]}]'::jsonb, now() - make_interval(days => 21 - n)
            FROM messaging.conversations t CROSS JOIN generate_series(1, 20) AS n
            WHERE t.parent_conversation_id = $4
            """,
            organizationId, writer, reader, channelId);
        await ExecuteAsync(
            """
            INSERT INTO messaging.thread_followers (org_id, account_id, thread_id, unfollowed, updated_at)
            SELECT $1, $2, t.id, false, now() FROM messaging.conversations t WHERE t.parent_conversation_id = $3
            """,
            organizationId, reader, channelId);
        await ExecuteAsync(
            """
            INSERT INTO messaging.read_states (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
            SELECT $1, $2, t.id, (abs(hashtext(t.id::text)) % 20), 0, 0, now()
            FROM messaging.conversations t WHERE t.parent_conversation_id = $3 AND abs(hashtext(t.id::text)) % 10 < 7
            """,
            organizationId, reader, channelId);
        await ExecuteAsync("ANALYZE messaging.messages; ANALYZE messaging.conversations; ANALYZE messaging.thread_followers; ANALYZE messaging.read_states;");
    }

    [SuppressMessage("Security", "CA2100", Justification = "The statement is the store's constant.")]
    private async Task<string> RunAsync(Guid organizationId, Guid reader, bool explain, DateTimeOffset? visibleFrom = null)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var statement = visibleFrom is null ? ThreadStore.ListFollowedSql : ThreadStore.ListFollowedLimitedSql;
        var sql = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + statement : statement;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = reader });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.MaxValue });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = false });
        if (visibleFrom is { } from)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = from });
        }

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
}
