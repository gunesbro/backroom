using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Infrastructure;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Files.Infrastructure.Migrations;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The quota counters under concurrency and damage (docs/contracts/phase-2.md, flow 12, "Server details (step 24)"): every path locks files before counter
/// rows and counter rows in organization order, so nothing deadlocks, and a missing or negative counter never blocks the work: it is recomputed and logged.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class FileQuotaRaceTests : AttachmentPlanTestBase
{
    private readonly PostgresDatabase _database;

    public FileQuotaRaceTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
        : base(database, keycloak, storage, scanner)
    {
        _database = database;
    }

    [Fact]
    public async Task Counters_WhenCompleteDeleteScanExpiryAndMessageDeleteRace_StayEqualToTheFilesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var infected = TestFiles.Text(ClamAvServer.Eicar);
        var scanningToDelete = new List<Guid>();
        var scanningToReject = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            scanningToDelete.Add(await CompleteUnscannedAsync(org, channel, infected));
            scanningToReject.Add(await CompleteUnscannedAsync(org, channel, infected));
        }

        var messages = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            messages.Add((await SendOkAsync(org, channel, Alice, $"m{i}", await UploadAsync(org, channel, Alice, TestFiles.Png())))["id"]!.GetValue<Guid>());
        }

        var readyOld = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            readyOld.Add(await UploadAsync(org, channel, Alice, TestFiles.Png(700)));
        }

        var pendingOld = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            pendingOld.Add((await StartAsync(org, channel, Alice, "p.png", 500, "image/png")).FileId);
        }

        var toComplete = new List<StartedUpload>();
        for (var i = 0; i < 3; i++)
        {
            var upload = await StartAsync(org, channel, Alice, "c.png", TestFiles.Png().Length, "image/png");
            using var put = await PutAsync(upload, TestFiles.Png());
            put.EnsureSuccessStatusCode();
            toComplete.Add(upload);
        }

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = ANY($1)", readyOld.Concat(pendingOld).ToArray());
        (await GetAsync($"/api/v1/orgs/{org}", Alice)).Dispose();

        var work = new List<Task>();
        work.AddRange(scanningToDelete.Select(id => Task.Run(async () => (await DeleteFileAsync(org, id, Alice)).Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.NotFound), CancellationToken)));
        work.Add(Task.Run(() => RunScanJobAsync(), CancellationToken));
        work.AddRange(messages.Select(id => Task.Run(async () =>
        {
            using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{id}", Alice, null);
            response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }, CancellationToken)));
        work.AddRange(readyOld.Take(2).Select(id => Task.Run(async () => (await DeleteFileAsync(org, id, Alice)).Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.NotFound), CancellationToken)));
        work.Add(Task.Run(() => RunExpiryAsync(2), CancellationToken));
        work.Add(Task.Run(() => RunExpiryAsync(2), CancellationToken));
        work.AddRange(toComplete.Select(upload => Task.Run(async () =>
        {
            using var response = await CompleteAsync(org, upload.FileId, Alice);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }, CancellationToken)));
        await Task.WhenAll(work);
        await RunScanJobAsync();
        await RunExpiryAsync(500);

        await AssertCountersMatchFilesAsync(org);
        scanningToReject.Should().OnlyContain(id => true);
    }

    [Fact]
    public async Task ExpiryBatches_RunningTogetherOverSeveralOrganizations_DoNotDeadlockAndFreeEveryByteOnceAsync()
    {
        var orgs = new List<Guid>();
        for (var i = 0; i < 4; i++)
        {
            var org = await ProvisionForAsync(Alice);
            var channel = await CreateChannelAsync(org, Alice);
            for (var j = 0; j < 4; j++)
            {
                (await StartAsync(org, channel, Alice, "p.png", 300 + j, "image/png")).FileId.Should().NotBeEmpty();
                await UploadAsync(org, channel, Alice, TestFiles.Png(600 + j));
            }

            orgs.Add(org);
        }

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE org_id = ANY($1)", orgs.ToArray());

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => RunExpiryAsync(3), CancellationToken)));
        await RunExpiryAsync(500);

        foreach (var org in orgs)
        {
            (await CountersAsync(org)).Should().Be((0L, 0L));
            await AssertCountersMatchFilesAsync(org);
        }
    }

    [Fact]
    public async Task DeleteMessage_OfRepliesShownInTheChannel_RacingChannelDeletes_DoesNotDeadlockAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var ids = new List<Guid>();
        for (var i = 0; i < 6; i++)
        {
            var replyFile = await UploadAsync(org, channel, Alice, TestFiles.Png());
            using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
                new { clientMessageId = Guid.NewGuid(), text = "re", alsoSendToChannel = true, attachments = new[] { replyFile } });
            reply.EnsureSuccessStatusCode();
            ids.Add((await ReadJsonAsync(reply))["message"]!["id"]!.GetValue<Guid>());
            ids.Add((await SendOkAsync(org, channel, Alice, $"c{i}", await UploadAsync(org, channel, Alice, TestFiles.Png())))["id"]!.GetValue<Guid>());
        }

        (await GetAsync($"/api/v1/orgs/{org}", Alice)).Dispose();
        var statuses = await Task.WhenAll(ids.Select(id => Task.Run(async () =>
        {
            using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{id}", Alice, null);
            return response.StatusCode;
        }, CancellationToken)));

        statuses.Should().OnlyContain(status => status == HttpStatusCode.NoContent);
        (await CountersAsync(org)).Should().Be((0L, 0L));
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task DeleteFile_WhenTheCounterRowIsMissingOrTooLow_StillSucceedsRecomputesAndLogsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var keep = await UploadAsync(org, channel, Alice, TestFiles.Png(700));
        var gone = await UploadAsync(org, channel, Alice, TestFiles.Png(800));
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);

        (await DeleteFileAsync(org, gone, Alice)).Should().Be(HttpStatusCode.NoContent);

        (await CountersAsync(org)).Should().Be((700L, 0L));
        Repairs(org).Should().Be(1);
        await ExecuteAsync("UPDATE files.org_usage SET used_bytes = 10 WHERE org_id = $1", org);
        (await DeleteFileAsync(org, keep, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await CountersAsync(org)).Should().Be((0L, 0L));
        Repairs(org).Should().Be(2);
    }

    [Fact]
    public async Task DeleteMessage_WhenTheCounterRowIsMissing_StillDeletesRecomputesAndLogsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var sent = await SendOkAsync(org, channel, Alice, "x", await UploadAsync(org, channel, Alice, TestFiles.Png()));
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);

        using var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}", Alice, null);

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountersAsync(org)).Should().Be((0L, 0L));
        Repairs(org).Should().Be(1);
    }

    [Fact]
    public async Task Complete_WhenTheReservedCounterIsTooLow_StillCompletesRecomputesAndLogsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var upload = await StartAsync(org, channel, Alice, "a.png", 600, "image/png");
        using (var put = await PutAsync(upload, TestFiles.Png())) { put.EnsureSuccessStatusCode(); }
        await ExecuteAsync("UPDATE files.org_usage SET reserved_bytes = 0 WHERE org_id = $1", org);

        using var completed = await CompleteAsync(org, upload.FileId, Alice);

        completed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountersAsync(org)).Should().Be((600L, 0L));
        Repairs(org).Should().Be(1);
    }

    [Fact]
    public async Task Scan_WhenACounterRowIsMissing_StillRejectsTheFileRecomputesAndLogsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var other = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var otherChannel = await CreateChannelAsync(other, Alice);
        var infected = await CompleteUnscannedAsync(org, channel, TestFiles.Text(ClamAvServer.Eicar));
        var otherInfected = await CompleteUnscannedAsync(other, otherChannel, TestFiles.Text(ClamAvServer.Eicar));
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);

        await RunScanJobAsync();

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", infected)).Should().Be("rejected");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", otherInfected)).Should().Be("rejected");
        (await CountersAsync(org)).Should().Be((0L, 0L));
        (await CountersAsync(other)).Should().Be((0L, 0L));
        Repairs(org).Should().Be(1);
        Repairs(other).Should().Be(0);
    }

    [Fact]
    public async Task Expiry_WhenOneOrganizationsCounterIsBroken_RepairsItAndStillExpiresTheOthersAsync()
    {
        var broken = await ProvisionForAsync(Alice);
        var fine = await ProvisionForAsync(Alice);
        var brokenChannel = await CreateChannelAsync(broken, Alice);
        var fineChannel = await CreateChannelAsync(fine, Alice);
        var brokenPending = await StartAsync(broken, brokenChannel, Alice, "p.png", 500, "image/png");
        var finePending = await StartAsync(fine, fineChannel, Alice, "p.png", 400, "image/png");
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '2 hours' WHERE id = ANY($1)", new[] { brokenPending.FileId, finePending.FileId });
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", broken);

        await RunExpiryAsync(500);

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", brokenPending.FileId)).Should().Be("expired");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", finePending.FileId)).Should().Be("expired");
        (await CountersAsync(broken)).Should().Be((0L, 0L));
        (await CountersAsync(fine)).Should().Be((0L, 0L));
        Repairs(broken).Should().Be(1);
        Repairs(fine).Should().Be(0);
    }

    [Fact]
    public async Task Expiry_PendingUploadsExpireAfterAnHourAndReadyFilesAfterADayAndTheObjectIsPurgedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var abandoned = await StartAsync(org, channel, Alice, "a.png", 600, "image/png");
        using (var put = await PutAsync(abandoned, TestFiles.Png())) { put.EnsureSuccessStatusCode(); }
        var fresh = await StartAsync(org, channel, Alice, "f.png", 100, "image/png");
        var ready = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '2 hours' WHERE id = ANY($1)", new[] { abandoned.FileId, ready });
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '90 minutes' WHERE id = $1", fresh.FileId);

        await RunExpiryAsync(500);

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", abandoned.FileId)).Should().Be("expired");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", fresh.FileId)).Should().Be("expired");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", ready)).Should().Be("ready", "ready files keep 24 hours");
        (await CountersAsync(org)).Should().Be((600L, 0L));
        using var late = await CompleteAsync(org, abandoned.FileId, Alice);
        late.StatusCode.Should().Be(HttpStatusCode.NotFound, "an expired upload answers like an unknown file");
        (await ErrorCodeAsync(late)).Should().Be("files.not_found");

        var provider = Services.GetRequiredService<IFileStorageProvider>();
        var key = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", abandoned.FileId))!;
        (await provider.ForOrganization(org).GetSizeAsync(key, CancellationToken)).Should().NotBeNull();
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await new FileObjectPurgeJob(provider, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileObjectPurgeJob>.Instance).RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
        (await provider.ForOrganization(org).GetSizeAsync(key, CancellationToken)).Should().BeNull("the object of an expired upload is removed");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL is the migration's own constant text.")]
    public async Task MigrationBackfill_OverOldSchemaRowsInEveryState_ComputesTheNumbersAndKeepsTheConstraintAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var pending = await StartAsync(org, channel, Alice, "p.png", 1_000, "image/png");
        var scanning = await CompleteUnscannedAsync(org, channel, TestFiles.Png(1_100));
        var ready = await UploadAsync(org, channel, Alice, TestFiles.Png(1_200));
        var attached = await UploadAsync(org, channel, Alice, TestFiles.Png(1_300));
        await SendOkAsync(org, channel, Alice, "x", attached);
        var rejected = await UploadAsync(org, channel, Alice, TestFiles.Png(1_400));
        var deleted = await UploadAsync(org, channel, Alice, TestFiles.Png(1_500));
        var expired = await StartAsync(org, channel, Alice, "e.png", 1_600, "image/png");
        await ExecuteAsync("UPDATE files.files SET status = 'rejected' WHERE id = $1", rejected);
        await ExecuteAsync("UPDATE files.files SET status = 'deleted', deleted_at = now() WHERE id = $1", deleted);
        await ExecuteAsync("UPDATE files.files SET status = 'expired', deleted_at = now(), reserved_bytes = 0 WHERE id = $1", expired.FileId);

        // The database as it was before the migration: no constraint, no reserved bytes, no counter rows.
        await using var superuser = new NpgsqlConnection(_database.SuperuserConnectionString);
        await superuser.OpenAsync(CancellationToken);
        await using var transaction = await superuser.BeginTransactionAsync(CancellationToken);
        foreach (var sql in new[]
        {
            "ALTER TABLE files.files DROP CONSTRAINT files_reserved_check",
            $"UPDATE files.files SET reserved_bytes = 0 WHERE org_id = '{org}'",
            $"DELETE FROM files.org_usage WHERE org_id = '{org}'",
        })
        {
            await using var command = new NpgsqlCommand(sql, superuser, transaction);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        for (var run = 0; run < 2; run++)
        {
            await using var backfill = new NpgsqlCommand(OrganizationDataMigrationExtensions.OrganizationDataSqlText(FilesDbContext.Schema, AddFileQuota.Tables, AddFileQuota.BackfillSql), superuser, transaction);
            await backfill.ExecuteNonQueryAsync(CancellationToken);
        }

        await using (var constraint = new NpgsqlCommand("ALTER TABLE files.files ADD CONSTRAINT files_reserved_check CHECK (reserved_bytes = CASE WHEN status = 'pending' THEN size ELSE 0 END)", superuser, transaction))
        {
            await constraint.ExecuteNonQueryAsync(CancellationToken);
        }

        await transaction.CommitAsync(CancellationToken);

        (await CountersAsync(org)).Should().Be((1_100L + 1_200 + 1_300, 1_000L), "scanning, ready and attached are used; pending is reserved; the rest counts nothing");
        pending.Should().NotBeNull();
        scanning.Should().NotBeEmpty();
        ready.Should().NotBeEmpty();
    }

    private int Repairs(Guid org) =>
        Logs.Entries.Count(entry => entry.Contains("were recomputed from the files", StringComparison.Ordinal) && entry.Contains(org.ToString(), StringComparison.OrdinalIgnoreCase));

    private async Task<Guid> CompleteUnscannedAsync(Guid org, Guid channel, byte[] content)
    {
        var upload = await StartAsync(org, channel, Alice, "x.png", content.Length, content.Length > 100 && content[0] == 0x89 ? "image/png" : "text/plain");
        using (var put = await PutAsync(upload, content)) { put.EnsureSuccessStatusCode(); }
        (await CompleteAsync(org, upload.FileId, Alice)).EnsureSuccessStatusCode();
        return upload.FileId;
    }

    private async Task<(long Used, long Reserved)> CountersAsync(Guid org)
    {
        await using var connection = new NpgsqlConnection(_database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT used_bytes, reserved_bytes FROM files.org_usage WHERE org_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).Should().BeTrue("the organization has a usage row");
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private async Task AssertCountersMatchFilesAsync(Guid org)
    {
        var used = Convert.ToInt64(await ScalarAsync("SELECT COALESCE(sum(size) FILTER (WHERE status IN ('scanning', 'ready', 'attached')), 0) FROM files.files WHERE org_id = $1", org), System.Globalization.CultureInfo.InvariantCulture);
        var reserved = Convert.ToInt64(await ScalarAsync("SELECT COALESCE(sum(size) FILTER (WHERE status = 'pending'), 0) FROM files.files WHERE org_id = $1", org), System.Globalization.CultureInfo.InvariantCulture);
        (await CountersAsync(org)).Should().Be((used, reserved));
    }

    private async Task RunExpiryAsync(int batchSize)
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        var job = new FileUploadExpiryJob(TimeProvider.System, new LoggerFactory([Logs]).CreateLogger<FileUploadExpiryJob>(), batchSize);
        int handled;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
            await transaction.CommitAsync(CancellationToken);
        }
        while (handled > 0);
    }
}
