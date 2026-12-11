using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
/// The conversation list with the participants of DMs and group DMs (docs/contracts/phase-2.md, "Server details (step 8)"): they come with the
/// page's one statement, read for the page's rows only through the primary key of <c>conversation_members</c>. 1,000 memberships of a heavy person,
/// a third of them group DMs of nine people. The statement runs as the application role under row-level security, like a request; the plans are
/// asserted and the timings written to the test output (reported in the PR).
/// </summary>
[Collection(CellCollection.Name)]
public sealed class DirectMessageQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private const int Conversations = 1000;
    private const int MessagesPerConversation = 30;
    private const int PageSize = 51;

    [Fact]
    public async Task List_WithParticipants_ReadsThemForThePageRowsOnlyThroughThePrimaryKeyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await AccountAsync(Alice);
        var reader = Guid.CreateVersion7();
        await SeedAsync(organizationId, alice, reader);

        foreach (var (name, sql, readState) in new[]
        {
            ("list", ConversationListSql.For(new ListShape(false, false, true, false, null, false, false, false)).Sql, false),
            ("list with read state", ConversationListSql.For(new ListShape(false, true, true, false, null, false, false, false)).Sql, true),
        })
        {
            var plan = await RunAsync(organizationId, reader, sql, readState, explain: true);
            var timings = new List<double>();
            for (var run = 0; run < 30; run++)
            {
                var watch = Stopwatch.StartNew();
                await RunAsync(organizationId, reader, sql, readState, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
            }

            timings.Sort();
            TestContext.Current.TestOutputHelper?.WriteLine(plan);
            TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Conversation {name} page ({PageSize - 1} items of {Conversations} memberships, a third of them group DMs of nine), 30 runs: p50 {timings[14]:F2} ms, p95 {timings[28]:F2} ms, max {timings[29]:F2} ms"));

            // One index probe (the primary key (conversation_id, account_id), or under load a skip scan of the account index: the planner may pick either) per row
            // of the page that is a DM kind, never one per membership. Whatever the index, the participants lookup (alias pm) runs at most for half the page.
            var loops = Regex.Matches(plan, @"on conversation_members pm \([^\n]*loops=(\d+)")
                .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            loops.Should().NotBeEmpty($"{name}: the participants are looked up through conversation_members");
            loops.Should().OnlyContain(count => count <= PageSize / 2, $"{name}: the participants run for the group DMs of the page only (a third of its rows), never for the other rows");
            plan.Should().NotContain("Seq Scan on conversation_members pm", $"{name}: no participants lookup reads the whole table");
        }
    }

    [SuppressMessage("Security", "CA2100", Justification = "The statement is the store's constant.")]
    private async Task<string> RunAsync(Guid organizationId, Guid reader, string statement, bool readState, bool explain)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var sql = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + statement : statement;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = reader });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.MaxValue });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        command.Parameters.Add(SyncStore.VisibleFromParameter(null));
        var output = new StringBuilder();
        var rows = 0;
        var withParticipants = 0;
        await using (var result = await command.ExecuteReaderAsync(CancellationToken))
        {
            while (await result.ReadAsync(CancellationToken))
            {
                rows++;
                if (explain)
                {
                    output.AppendLine(result.GetString(0));
                }
                else if (!result.IsDBNull(result.FieldCount - 1))
                {
                    withParticipants++;
                    result.GetFieldValue<Guid[]>(result.FieldCount - 1).Should().HaveCount(8, "the other eight of nine people");
                }
            }
        }

        if (!explain)
        {
            rows.Should().Be(PageSize);
            withParticipants.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(PageSize);
        }

        await transaction.RollbackAsync(CancellationToken);
        return output.ToString();
    }

    private async Task SeedAsync(Guid organizationId, Guid writer, Guid reader)
    {
        await ExecuteAsync(
            """
            INSERT INTO messaging.conversations (id, org_id, kind, name, name_key, pair_key, created_by, created_at, member_count, change_seq, last_message_seq, last_message_at)
            SELECT gen_random_uuid(), $1,
                CASE WHEN i % 3 = 0 THEN 'group_dm' ELSE 'public_channel' END,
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
        // Seven more people in every group DM (nine with the writer and the reader).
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
                '[{"type":"paragraph","content":[{"type":"text","text":"seeded"}]}]'::jsonb, now() - interval '1 day'
            FROM messaging.conversations c CROSS JOIN generate_series(1, $4) AS n
            WHERE c.org_id = $1
            """,
            organizationId, writer, reader, MessagesPerConversation);
        // Statistics as on a settled database.
        await ExecuteAsync("VACUUM ANALYZE messaging.messages");
        await ExecuteAsync("ANALYZE messaging.conversations");
        await ExecuteAsync("ANALYZE messaging.conversation_members");
    }
}
