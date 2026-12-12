using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Files.Infrastructure;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The Files tab's candidate statements on a busy conversation (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): 60,000 attached files in the conversation
/// (a tenth of them images, a seventh shared by the person asked about, so the two filters overlap in every seventieth and each also matches rows the other drops) among 60,000 files of other conversations, unattached and deleted ones included, on analyzed
/// tables, run as the application role under row-level security like a request. Each variant must walk its own partial index, read no table sequentially and read
/// only about a page of rows; the timings are written to the test output and reported in the PR.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ConversationFilesQueryTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : FilesTestBase(database, keycloak, storage, scanner), IAsyncLifetime
{
    private const int Files = 60_000;
    private const int PageSize = 101;
    private const int Runs = 30;

    private readonly List<Guid> _seededOrganizations = [];

    /// <summary>The seeded files are not the other tests' business: batch jobs (upload expiry, purge) read every row of the shared database, so they are deleted when the test ends.</summary>
    public new async ValueTask DisposeAsync()
    {
        if (_seededOrganizations.Count > 0)
        {
            await ExecuteAsync("DELETE FROM files.files WHERE org_id = ANY($1)", _seededOrganizations.ToArray());
        }

        await base.DisposeAsync();
    }

    [Fact]
    public async Task Candidates_OnABusyConversation_WalkTheirOwnIndexAndStayBoundedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var conversationId = await CreateChannelAsync(organizationId, Alice);
        var sharer = Guid.CreateVersion7();
        _seededOrganizations.Add(organizationId);
        await SeedAsync(organizationId, conversationId, sharer);
        var report = new StringBuilder();
        var maxDate = DateTimeOffset.MaxValue;
        var maxId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

        foreach (var (name, sql, kind, uploader, cursorAt, index) in new[]
        {
            ("no filter, first page", ConversationFileStore.ListSql, (string?)null, (Guid?)null, maxDate, "files_conversation_idx"),
            ("no filter, deep page", ConversationFileStore.ListSql, (string?)null, (Guid?)null, DateTimeOffset.UtcNow.AddMinutes(-40_000), "files_conversation_idx"),
            ("kind, first page", ConversationFileStore.ListByKindSql, "image", (Guid?)null, maxDate, "files_conversation_kind_idx"),
            ("kind, deep page", ConversationFileStore.ListByKindSql, "image", (Guid?)null, DateTimeOffset.UtcNow.AddMinutes(-40_000), "files_conversation_kind_idx"),
            ("sharer, first page", ConversationFileStore.ListByUploaderSql, (string?)null, sharer, maxDate, "files_conversation_uploader_idx"),
            ("kind and sharer, first page", ConversationFileStore.ListByKindAndUploaderSql, "image", sharer, maxDate, "files_conversation_uploader_kind_idx"),
            ("kind and sharer, deep page", ConversationFileStore.ListByKindAndUploaderSql, "image", sharer, DateTimeOffset.UtcNow.AddMinutes(-40_000), "files_conversation_uploader_kind_idx"),
        })
        {
            var (plan, _) = await RunAsync(organizationId, conversationId, sql, kind, uploader, cursorAt, explain: true);
            plan.Should().Contain(index, name);
            plan.Should().NotContain("Seq Scan on files", name);
            plan.Should().NotContain("Gather", name).And.NotContain("Sort", name);
            // The walk reads the page and little else: the rows the filters drop are the other kind or sharer on the way, never the whole conversation.
            var scanned = Regex.Matches(plan, @"Index (?:Only )?Scan using \w+ on files f\s*\(actual time=[\d.]+\.\.[\d.]+ rows=(\d+)").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            var removed = Regex.Matches(plan, @"Rows Removed by Filter: (\d+)").Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
            scanned.Should().NotBeEmpty(name);
            removed.Should().Be(0, $"{name}: every filter is a column of the index, so the walk drops nothing");
            scanned.Max().Should().Be(PageSize, $"{name}: the walk reads exactly the page");

            var timings = new List<double>();
            var rows = 0;
            for (var run = 0; run < Runs; run++)
            {
                var watch = Stopwatch.StartNew();
                (_, rows) = await RunAsync(organizationId, conversationId, sql, kind, uploader, cursorAt, explain: false);
                timings.Add(watch.Elapsed.TotalMilliseconds);
            }

            rows.Should().Be(PageSize, $"{name}: a full page");
            timings.Sort();
            report.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{name}: p50 {timings[Runs / 2]:F2} ms, p95 {timings[(Runs * 95 / 100) - 1]:F2} ms, max {timings[^1]:F2} ms, {scanned.Max()} rows read, {removed} dropped"));
            timings[(Runs * 95 / 100) - 1].Should().BeLessThan(500, name);
            TestContext.Current.TestOutputHelper?.WriteLine(name + Environment.NewLine + plan);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report.ToString());
    }

    private async Task<(string Plan, int Rows)> RunAsync(
        Guid organizationId, Guid conversationId, string sql, string? kind, Guid? uploader, DateTimeOffset cursorAt, bool explain)
    {
        await using var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
            await context.ExecuteNonQueryAsync(CancellationToken);
        }

        var statement = explain ? "EXPLAIN (ANALYZE, BUFFERS, COSTS OFF) " + sql : sql;
#pragma warning disable CA2100 // The statements are the store's constants.
        await using var command = new NpgsqlCommand(statement, connection, transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = cursorAt });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff") });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.MinValue });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = PageSize });
        if (uploader is { } who)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = who });
        }

        if (kind is not null)
        {
            command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind });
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

    private async Task SeedAsync(Guid organizationId, Guid conversationId, Guid sharer)
    {
        var other = Guid.CreateVersion7();
        // File n of the conversation was uploaded Files - n minutes ago; every tenth is an image (the rest documents), every fiftieth is the sharer's, the rest are
        // other people's. Messages are not needed: the statement reads only this table.
        await ExecuteAsync(
            """
            INSERT INTO files.files (id, org_id, uploader_account_id, conversation_id, name, size, declared_type, detected_type, kind, storage_key, status, created_at, shared_at, ready_at, message_id, disposition_stored)
            SELECT gen_random_uuid(), $1, CASE WHEN n % 7 = 0 THEN $3 ELSE gen_random_uuid() END, $2, 'f' || n, 1000, 'image/png', 'image/png',
                CASE WHEN n % 10 = 0 THEN 'image' ELSE 'document' END, $1 || '/' || gen_random_uuid(), 'attached', now() - make_interval(mins => ($4 - n)::int), now() - make_interval(mins => ($4 - n)::int), now(), gen_random_uuid(), true
            FROM generate_series(1, $4) AS n
            """,
            organizationId, conversationId, sharer, Files);
        // Other conversations of the organization: attached, deleted and merely ready files, as many again.
        await ExecuteAsync(
            """
            INSERT INTO files.files (id, org_id, uploader_account_id, conversation_id, name, size, declared_type, detected_type, kind, storage_key, status, created_at, shared_at, ready_at, message_id, disposition_stored, deleted_at)
            SELECT gen_random_uuid(), $1, gen_random_uuid(), gen_random_uuid(), 'o' || n, 1000, 'image/png', 'image/png', 'image', $1 || '/' || gen_random_uuid(),
                CASE n % 3 WHEN 0 THEN 'attached' WHEN 1 THEN 'deleted' ELSE 'ready' END, now() - make_interval(mins => (n % 5000)::int), CASE WHEN n % 3 = 0 THEN now() - make_interval(mins => (n % 5000)::int) END, now(),
                CASE WHEN n % 3 = 2 THEN NULL ELSE gen_random_uuid() END, true, CASE WHEN n % 3 = 1 THEN now() END
            FROM generate_series(1, $2) AS n
            """,
            organizationId, Files);
        await ExecuteAsync("VACUUM ANALYZE files.files");
    }
}
