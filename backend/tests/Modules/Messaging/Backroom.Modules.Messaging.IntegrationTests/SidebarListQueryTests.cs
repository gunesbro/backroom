using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Messaging.Application.Conversations;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The conversation list with prefs, filters and the participant search (docs/contracts/phase-2.md, "Server details (step 17)") on a heavy person's
/// data: 1,000 memberships of 150 messages each, a third of them group DMs of nine people, a fifth with prefs. Every statement runs as the application
/// role under row-level security, like a request. No plan may read the messages table sequentially; the timings (list with and without the prefs join)
/// are written to the test output and reported in the PR.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SidebarListQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private const int Conversations = 1000;
    private const int MessagesPerConversation = 150;
    private const int PageSize = 51;
    private const int Runs = 30;
    private const int SearchIds = 200;

    private sealed record Scenario(string Name, ListShape Shape, bool NoMatch = false, bool AsWriter = false);

    [Fact]
    public async Task List_WithPrefsFiltersAndSearch_OnAHeavyAccount_StaysBoundedAndOnIndexesAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedAsync(organizationId, alice, reader);
        var people = (await QueryAsync("SELECT account_id FROM messaging.conversation_members WHERE org_id = $1 AND account_id NOT IN ($2, $3) LIMIT $4", organizationId, alice, reader, SearchIds))
            .Select(row => (Guid)row[0]!).ToArray();
        people.Should().HaveCount(SearchIds);

        Scenario[] scenarios =
        [
            new("before (no prefs join)", new ListShape(false, true, false, false, null, false, false, false)),
            new("default with prefs", new ListShape(false, true, false, true, null, false, false, false)),
            new("kind direct", new ListShape(false, true, true, true, null, false, true, false)),
            new("filter starred", new ListShape(false, true, false, true, ConversationFilters.Starred, false, false, false)),
            new("filter muted", new ListShape(false, true, false, true, ConversationFilters.Muted, false, false, false)),
            new("filter groups", new ListShape(false, true, false, true, ConversationFilters.Groups, false, false, false)),
            new("filter unread", new ListShape(false, true, false, true, ConversationFilters.Unread, false, false, false)),
            new("q (200 account ids)", new ListShape(false, true, false, true, null, false, false, true)),
            new("q + groups + participants", new ListShape(false, true, true, true, ConversationFilters.Groups, false, false, true)),
            new("no match: q (200 other ids)", new ListShape(false, true, false, true, null, false, false, true), NoMatch: true),
            new("no match: starred (no prefs rows)", new ListShape(false, true, false, true, ConversationFilters.Starred, false, false, false), NoMatch: true, AsWriter: true),
            new("no match: muted (no prefs rows)", new ListShape(false, true, false, true, ConversationFilters.Muted, false, false, false), NoMatch: true, AsWriter: true),
            new("default with prefs, plan limit", new ListShape(false, true, false, true, null, false, false, false, Limited: true)),
            new("filter unread, plan limit", new ListShape(false, true, false, true, ConversationFilters.Unread, false, false, false, Limited: true)),
            new("before (no prefs join), plan limit", new ListShape(false, true, false, false, null, false, false, false, Limited: true)),
        ];

        var report = new StringBuilder();
        foreach (var scenario in scenarios)
        {
            var account = scenario.AsWriter ? alice : reader;
            var ids = scenario.NoMatch && !scenario.AsWriter ? Enumerable.Range(0, SearchIds).Select(_ => Guid.NewGuid()).ToArray() : people;
            var (plan, _) = await RunAsync(organizationId, account, scenario.Shape, ids, explain: true);
            plan.Should().NotContain("Seq Scan on messages", $"{scenario.Name}: no statement reads the whole message table");
            if (scenario.Shape.Limited)
            {
                // The boundary probe runs for rows of the page (and, for the unread filter, the candidates walked to fill it), never for every membership.
                var probes = System.Text.RegularExpressions.Regex.Matches(plan, @"messages_conversation_created_idx[^\n]*loops=(\d+)")
                    .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
                probes.Should().NotBeEmpty($"{scenario.Name}: the boundary is a probe of the (conversation_id, created_at) index")
                    .And.OnlyContain(count => count <= 2 * PageSize, $"{scenario.Name}: probes are bounded by the page");
            }

            var timings = new List<double>();
            for (var run = 0; run < Runs; run++)
            {
                var watch = Stopwatch.StartNew();
                var (_, rows) = await RunAsync(organizationId, account, scenario.Shape, ids, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
                if (scenario.NoMatch)
                {
                    rows.Should().BeEmpty();
                }
                else
                {
                    rows.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(PageSize);
                }
            }

            timings.Sort();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{scenario.Name}: p50 {timings[Runs / 2]:F2} ms, p95 {timings[(Runs * 95 / 100) - 1]:F2} ms, max {timings[^1]:F2} ms"));
            timings[(Runs * 95 / 100) - 1].Should().BeLessThan(500, $"{scenario.Name} stays well inside the 500 ms budget of a search page");
            TestContext.Current.TestOutputHelper?.WriteLine(scenario.Name + Environment.NewLine + plan);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    [Fact]
    public async Task List_PreviewProbe_OverManyDeletedAndTextlessRows_ReadsOnlyTheWindowOnThePartialIndexAsync()
    {
        const int Deleted = 20_000;
        const int TextLess = 20_000;
        var organizationId = await ProvisionForAsync(Alice);
        var writer = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        var conversation = Guid.CreateVersion7();
        var original = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            VALUES ($2, $1, 'public_channel', 'many', 'many', $3, now() - interval '1 day', 2, $4, $4, now())
            """,
            organizationId, conversation, writer, (long)(Deleted + TextLess + 2));
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, $2, a.id, 'member', now() - interval '1 day', 0, $3 FROM (VALUES ($3::uuid), ($4::uuid)) AS a(id)
            """,
            organizationId, conversation, writer, reader);
        // seq 1: the original text message; then deleted rows; then live rows without text (forwards without a note) on top.
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            VALUES ($3, $1, $2, 1, 1, $4, gen_random_uuid(), 'old text', '[{"type":"paragraph","children":[{"type":"text","text":"old text"}]}]'::jsonb, now())
            """,
            organizationId, conversation, original, writer);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, deleted_at)
            SELECT gen_random_uuid(), $1, $2, 1 + n, 1 + n, $3, gen_random_uuid(), now(), now() FROM generate_series(1, $4) AS n
            """,
            organizationId, conversation, writer, Deleted);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, forward_of_message_id)
            SELECT gen_random_uuid(), $1, $2, 1 + $5 + n, 1 + $5 + n, $3, gen_random_uuid(), now(), $4 FROM generate_series(1, $6) AS n
            """,
            organizationId, conversation, writer, original, Deleted, TextLess);
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");

        var (plan, _) = await RunAsync(organizationId, reader, new ListShape(false, true, false, true, null, false, false, false), [], explain: true);

        TestContext.Current.TestOutputHelper?.WriteLine(plan);
        plan.Should().Contain("Backward using messages_unread_idx", "the look-back reads the partial index of live rows, newest first");
        plan.Should().NotContain("Seq Scan on messages");
        var total = System.Text.RegularExpressions.Regex.Match(plan, @"Buffers: shared (?:hit=(?<hit>\d+))?(?: ?read=(?<read>\d+))?");
        var buffers = (total.Groups["hit"].Success ? int.Parse(total.Groups["hit"].Value, CultureInfo.InvariantCulture) : 0)
            + (total.Groups["read"].Success ? int.Parse(total.Groups["read"].Value, CultureInfo.InvariantCulture) : 0);
        buffers.Should().BeLessThan(1_000, "the whole page statement stays within a few hundred buffers however many deleted or text-less rows the conversation has");
    }

    [SuppressMessage("Security", "CA2100", Justification = "The statement is the store's constant.")]
    private async Task<(string Plan, IReadOnlyList<Guid> Ids)> RunAsync(Guid organizationId, Guid reader, ListShape shape, Guid[] people, bool explain)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var built = ConversationListSql.For(shape);
        var statement = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + built.Sql : built.Sql;
        await using var command = new NpgsqlCommand(statement, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = reader });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.MaxValue });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        command.Parameters.Add(SyncStore.VisibleFromParameter(shape.Limited ? DateTimeOffset.UtcNow.AddDays(-14) : null));
        if (shape.Prefs)
        {
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
        }

        if (shape.HasParticipantFilter)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = people });
        }

        var output = new List<Guid>();
        var plan = new StringBuilder();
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
                    output.Add(result.GetGuid(0));
                }
            }
        }

        await transaction.RollbackAsync(CancellationToken);
        return (plan.ToString(), output);
    }

    private async Task SeedAsync(Guid organizationId, Guid writer, Guid reader)
    {
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, pair_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            SELECT gen_random_uuid(), $1, CASE WHEN i % 3 = 0 THEN 'group_dm' ELSE 'public_channel' END,
                CASE WHEN i % 3 = 0 THEN NULL ELSE 'c' || i END,
                CASE WHEN i % 3 = 0 THEN NULL ELSE 'c' || i END,
                CASE WHEN i % 3 = 0 THEN 'group_dm:seed' || i END,
                $2, now() - interval '1 day', CASE WHEN i % 3 = 0 THEN 9 ELSE 2 END, $4, $4, now() - make_interval(mins => i)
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
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by)
            SELECT $1, c.id, gen_random_uuid(), 'member', now() - interval '1 day', 0, $2
            FROM messaging.conversations c CROSS JOIN generate_series(1, 7)
            WHERE c.org_id = $1 AND c.kind = 'group_dm'
            """,
            organizationId, writer);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, c.id, n, n, CASE WHEN n % 3 = 0 THEN $3 ELSE $2 END, gen_random_uuid(), 'seeded',
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now() - make_interval(hours => ($4 - n) * 4)
            FROM messaging.conversations c CROSS JOIN generate_series(1, $4) AS n
            WHERE c.org_id = $1
            """,
            organizationId, writer, reader, MessagesPerConversation);
        // A quarter of the conversations are entirely older than a 14-day plan limit; in the others the newest 80 or so messages are inside it.
        await ExecuteAsync(
            """
            UPDATE messaging.conversations SET last_message_at = last_message_at - interval '30 days' WHERE org_id = $1 AND abs(hashtext(id::text)) % 4 = 1;
            """,
            organizationId);
        await ExecuteAsync(
            """
            UPDATE messaging.messages m SET created_at = m.created_at - interval '30 days'
            FROM messaging.conversations c WHERE c.org_id = $1 AND m.conversation_id = c.id AND abs(hashtext(c.id::text)) % 4 = 1
            """,
            organizationId);
        await ExecuteAsync(
            """
            INSERT INTO messaging.read_states (org_id, account_id, conversation_id, last_read_seq, seen_seq, version, updated_at)
            SELECT $1, $2, c.id, p.position, p.position, 0, now()
            FROM messaging.conversations c
            CROSS JOIN LATERAL (SELECT (abs(hashtext(c.id::text)) % ($3 + 1))::bigint AS position) AS p
            WHERE c.org_id = $1 AND abs(hashtext(c.id::text)) % 10 < 7
            """,
            organizationId, reader, MessagesPerConversation);
        // A fifth of the conversations carry prefs: starred, muted for good or hidden up to a position.
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversation_prefs (org_id, account_id, conversation_id, starred, muted_until, hidden_until_seq)
            SELECT $1, $2, c.id, abs(hashtext(c.id::text)) % 5 = 0,
                CASE WHEN abs(hashtext(c.id::text)) % 7 = 0 THEN 'infinity'::timestamptz END,
                CASE WHEN abs(hashtext(c.id::text)) % 11 = 0 THEN 10 END
            FROM messaging.conversations c
            WHERE c.org_id = $1 AND (abs(hashtext(c.id::text)) % 5 = 0 OR abs(hashtext(c.id::text)) % 7 = 0 OR abs(hashtext(c.id::text)) % 11 = 0)
            """,
            organizationId, reader);
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");
        await ExecuteAsync("ANALYZE messaging.read_states");
        await ExecuteAsync("ANALYZE messaging.conversation_prefs");
    }

    [SuppressMessage("Security", "CA2100", Justification = "The SQL comes from the test; values are parameters.")]
    private async Task<List<object[]>> QueryAsync(string sql, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        var rows = new List<object[]>();
        await using var result = await command.ExecuteReaderAsync(CancellationToken);
        while (await result.ReadAsync(CancellationToken))
        {
            var row = new object[result.FieldCount];
            result.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }
}
