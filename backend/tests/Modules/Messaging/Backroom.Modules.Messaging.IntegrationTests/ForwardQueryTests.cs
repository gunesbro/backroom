using System.Diagnostics;
using System.Reflection;
using AwesomeAssertions;
using Npgsql;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>What a page of copies and a forward cost (Performance rules): one statement per page on primary keys, and the forward call well under the send budget.</summary>
[Collection(CellCollection.Name)]
public sealed class ForwardQueryTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    private const string OriginsSqlName = "s_forwardOriginsSql";

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The statement is a constant of the store under test, never user input.")]
    public async Task ForwardOriginsStatement_ForAPageOfOneHundredCopies_UsesPrimaryKeyProbesAsync()
    {
        var (organizationId, general, other, alice, bob) = await TwoChannelsAsync();
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, $2, 1000 + g, 1000 + g, $3, gen_random_uuid(), 'o', '[]', now() FROM generate_series(1, 100) AS g
            """,
            organizationId, general, alice);
        await ExecuteAsync("UPDATE messaging.conversations SET change_seq = 1100, last_message_seq = 1100 WHERE id = $1", general);
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, forward_of_message_id)
            SELECT gen_random_uuid(), $1, $2, row_number() OVER (), row_number() OVER (), $3, gen_random_uuid(), now(), id
            FROM messaging.messages WHERE conversation_id = $4 AND seq > 1000
            """,
            organizationId, other, alice, general);
        var ids = new List<Guid>();
        await using (var connection = new NpgsqlConnection(Database.SuperuserConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using (var analyze = new NpgsqlCommand("ANALYZE messaging.messages; ANALYZE messaging.conversations; ANALYZE messaging.conversation_members; SET enable_seqscan = off", connection))
            {
                await analyze.ExecuteNonQueryAsync(CancellationToken);
            }

            await using var select = new NpgsqlCommand("SELECT DISTINCT forward_of_message_id FROM messaging.messages WHERE org_id = $1 AND forward_of_message_id IS NOT NULL", connection);
            select.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            await using (var reader = await select.ExecuteReaderAsync(CancellationToken))
            {
                while (await reader.ReadAsync(CancellationToken))
                {
                    ids.Add(reader.GetGuid(0));
                }
            }

            var sql = (string)typeof(Backroom.Modules.Messaging.Infrastructure.MessagingModule).Assembly
                .GetType("Backroom.Modules.Messaging.Infrastructure.MessageStore")!
                .GetField(OriginsSqlName, BindingFlags.NonPublic | BindingFlags.Static)!
                .GetValue(null)!;
            var plan = new List<string>();
            await using (var command = new NpgsqlCommand("EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF) " + sql, connection))
            {
                command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. ids] });
                command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = bob });
                command.Parameters.Add(Backroom.Modules.Messaging.Infrastructure.SyncStore.VisibleFromParameter(DateTimeOffset.UtcNow.AddDays(-14)));
                await using var reader = await command.ExecuteReaderAsync(CancellationToken);
                while (await reader.ReadAsync(CancellationToken))
                {
                    plan.Add(reader.GetString(0));
                }
            }

            TestContext.Current.SendDiagnosticMessage("ForwardOriginsSql plan (100 originals):\n" + string.Join('\n', plan));
            ids.Should().HaveCount(100);
            string.Join('\n', plan).Should().NotContain("Seq Scan on messages o", "the originals are probed by primary key");
        }
    }

    [Fact]
    public async Task History_OfAPageOfOneHundredCopies_AndForwardToTenTargets_StayWellInsideTheBudgetAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 100);
        var pages = new List<double>();
        for (var index = 0; index < 20; index++)
        {
            var watch = Stopwatch.StartNew();
            var page = await HistoryAsync(organizationId, other, Bob, "?limit=100");
            pages.Add(watch.Elapsed.TotalMilliseconds);
            page.Should().HaveCount(100);
        }

        var targets = new List<Guid>();
        for (var index = 0; index < 10; index++)
        {
            targets.Add(await CreateChannelAsync(organizationId, Alice, $"Target {index}"));
        }

        var forwards = new List<double>();
        for (var index = 0; index < 5; index++)
        {
            var one = (await SendMessageAsync(organizationId, general, Alice, $"m{index}"))["id"]!.GetValue<Guid>();
            var watch = Stopwatch.StartNew();
            using var response = await ForwardAsync(organizationId, one, Alice, [.. targets.Select(id => (object)new { conversationId = id })]);
            forwards.Add(watch.Elapsed.TotalMilliseconds);
            response.EnsureSuccessStatusCode();
        }

        TestContext.Current.SendDiagnosticMessage(
            $"History page of 100 copies: p50 {Percentile(pages, 0.5):F1} ms, p95 {Percentile(pages, 0.95):F1} ms. Forward to 10 targets: p50 {Percentile(forwards, 0.5):F1} ms, p95 {Percentile(forwards, 0.95):F1} ms (includes the HTTP round trip).");
        Percentile(pages, 0.95).Should().BeLessThan(500);
        Percentile(forwards, 0.95).Should().BeLessThan(2000);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The statements are constants of the store under test, never user input.")]
    public async Task CountAndListLiveCopiesStatements_UseTheForwardIndexAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 100);

        // Ordinary messages around the copies, so the forward index is the selective one, as in a real cell. With only
        // the copies in the table, any partial index over live messages is as good and the plan is a coin toss.
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
            SELECT gen_random_uuid(), $1, $2, 2000 + g, 2000 + g, $3, gen_random_uuid(), 'o', '[]', now() FROM generate_series(1, 5000) AS g
            """,
            organizationId, other, alice);
        await ExecuteAsync("UPDATE messaging.conversations SET change_seq = 7000, last_message_seq = 7000 WHERE id = $1", other);
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        foreach (var statement in new[] { "ANALYZE messaging.messages", "SET enable_seqscan = off" })
        {
            await using var prepare = new NpgsqlCommand(statement, connection);
            await prepare.ExecuteNonQueryAsync(CancellationToken);
        }

        var storeType = typeof(Backroom.Modules.Messaging.Infrastructure.MessagingModule).Assembly.GetType("Backroom.Modules.Messaging.Infrastructure.MessageStore")!;
        foreach (var (name, extra) in new[] { ("CountLiveCopiesSql", 0), ("ListLiveCopiesSql", 3) })
        {
            var sql = (string)storeType.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF) " + sql, connection);
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = original });
            if (extra > 0)
            {
                command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Empty });
                command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Empty });
                command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 100 });
            }

            var plan = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync(CancellationToken))
            {
                while (await reader.ReadAsync(CancellationToken))
                {
                    plan.Add(reader.GetString(0));
                }
            }

            TestContext.Current.SendDiagnosticMessage($"{name} plan:\n" + string.Join('\n', plan));
            string.Join('\n', plan).Should().Contain("messages_forward_idx", name);
        }
    }

    private static double Percentile(List<double> values, double fraction)
    {
        var sorted = values.Order().ToList();
        return sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(fraction * sorted.Count) - 1)];
    }
}
