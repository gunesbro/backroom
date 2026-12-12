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
using Backroom.Modules.Files.Infrastructure.Scanning;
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
        // Runs until nothing is due: the database is shared, and a batch takes only the 50 oldest due files.
        await RunPurgeAsync();
        (await provider.ForOrganization(org).GetSizeAsync(key, CancellationToken)).Should().BeNull("the object of an expired upload is removed");
        (await ScalarAsync("SELECT first_purged_at IS NOT NULL FROM files.files WHERE id = $1", abandoned.FileId)).Should().Be(true, "the first delete is recorded");
        Logs.Entries.Should().NotContain(entry => entry.Contains("could not delete", StringComparison.Ordinal), "a failed delete would leave the file for a later run and hide behind the loop");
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

    [Fact]
    public async Task Purge_WhenAPutFinishesAfterTheFirstDeleteOfANeverCompletedFile_DeletesTheObjectAgainAfterADayAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var expired = await StartAsync(org, channel, Alice, "a.png", 600, "image/png");
        var deletedWhilePending = await StartAsync(org, channel, Alice, "b.png", 500, "image/png");
        var completed = await UploadAsync(org, channel, Alice, TestFiles.Png(400));
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '2 hours' WHERE id = ANY($1)", new[] { expired.FileId, deletedWhilePending.FileId });
        (await DeleteFileAsync(org, deletedWhilePending.FileId, Alice)).Should().Be(HttpStatusCode.NoContent);
        await RunExpiryAsync(500);
        (await DeleteFileAsync(org, completed, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await ScalarAsync("SELECT count(*) FROM files.files WHERE id = ANY($1) AND final_purge_at = created_at + interval '24 hours'", new[] { expired.FileId, deletedWhilePending.FileId })).Should().Be(2L);
        (await ScalarAsync("SELECT final_purge_at = created_at + interval '24 hours' FROM files.files WHERE id = $1", completed)).Should().Be(true, "a completed file that leaves within a day gets the second delete too");

        // The first purge, with the late PUT of both uploads still to come.
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '2 hours' WHERE id = $1", completed);
        await RunPurgeAsync();
        var keys = new Dictionary<Guid, string>();
        foreach (var id in new[] { expired.FileId, deletedWhilePending.FileId, completed })
        {
            keys[id] = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", id))!;
        }

        var storage = Services.GetRequiredService<IFileStorageProvider>().ForOrganization(org);
        foreach (var key in keys.Values)
        {
            (await storage.GetSizeAsync(key, CancellationToken)).Should().BeNull("the first purge removes the object");
        }

        (await ScalarAsync("SELECT object_deleted_at IS NULL AND first_purged_at IS NOT NULL FROM files.files WHERE id = $1", expired.FileId)).Should().Be(true, "the file is not done after its first delete");
        (await ScalarAsync("SELECT object_deleted_at IS NULL AND first_purged_at IS NOT NULL FROM files.files WHERE id = $1", completed)).Should().Be(true, "a completed file is not done after its first delete either");

        // The slow PUT finishes now, after the purge.
        await PutObjectDirectlyAsync(org, expired.FileId, TestFiles.Png(600));
        await PutObjectDirectlyAsync(org, deletedWhilePending.FileId, TestFiles.Png(500));
        await RunPurgeAsync();
        (await storage.GetSizeAsync(keys[expired.FileId], CancellationToken)).Should().NotBeNull("the second delete is not due before 24 hours after creation");

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours', final_purge_at = now() - interval '1 minute' WHERE id = $1", expired.FileId);
        await RunPurgeAsync();
        (await storage.GetSizeAsync(keys[expired.FileId], CancellationToken)).Should().BeNull("the second delete removes what the late PUT left");
        (await ScalarAsync("SELECT object_deleted_at IS NOT NULL FROM files.files WHERE id = $1", expired.FileId)).Should().Be(true);
        (await storage.GetSizeAsync(keys[deletedWhilePending.FileId], CancellationToken)).Should().NotBeNull("its own second delete is still not due");
        (await ScalarAsync("SELECT object_deleted_at IS NULL FROM files.files WHERE id = $1", deletedWhilePending.FileId)).Should().Be(true);
    }

    [Fact]
    public async Task Recompute_WhenTwoRepairsOfAMissingRowRace_SeesTheOthersCommittedChangeAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var first = await UploadAsync(org, channel, Alice, TestFiles.Png(700));
        var second = await UploadAsync(org, channel, Alice, TestFiles.Png(800));
        await UploadAsync(org, channel, Alice, TestFiles.Png(900));
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);

        await using var one = new NpgsqlConnection(_database.SuperuserConnectionString);
        await using var two = new NpgsqlConnection(_database.SuperuserConnectionString);
        await one.OpenAsync(CancellationToken);
        await two.OpenAsync(CancellationToken);
        await using var oneTransaction = await one.BeginTransactionAsync(CancellationToken);
        await using var twoTransaction = await two.BeginTransactionAsync(CancellationToken);
        await DeleteRowAsync(one, oneTransaction, first);
        await DeleteRowAsync(two, twoTransaction, second);
        await QuotaCounters.RecomputeAsync(one, oneTransaction, org, CancellationToken);

        // The second repair waits for the first one's row, and counts after the first has committed.
        var waiting = Task.Run(() => QuotaCounters.RecomputeAsync(two, twoTransaction, org, CancellationToken), CancellationToken);
        await Task.Delay(750, CancellationToken);
        waiting.IsCompleted.Should().BeFalse("the row is locked by the first repair");
        await oneTransaction.CommitAsync(CancellationToken);
        await waiting.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        await twoTransaction.CommitAsync(CancellationToken);

        (await CountersAsync(org)).Should().Be((900L, 0L));
    }

    [Fact]
    public async Task StartUpload_WhenTheCounterRowWasMissing_CountsTheExistingFilesInsteadOfStartingFromZeroAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await UploadAsync(org, channel, Alice, TestFiles.Png(700));
        await StartAsync(org, channel, Alice, "p.png", 50, "image/png");
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);
        Limits.Set(org, null, 800);

        using var refused = await StartUploadAsync(org, Alice, new { conversationId = channel, name = "f.png", size = 100, contentType = "image/png" });
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict, "700 used and 50 reserved leave no room for 100 more of 800");

        Limits.Set(org, null, 10_000);
        (await StartAsync(org, channel, Alice, "g.png", 100, "image/png")).FileId.Should().NotBeEmpty();
        (await CountersAsync(org)).Should().Be((700L, 150L));
    }

    [Fact]
    public async Task ScanBatch_WhenAFileOfALaterOutcomeIsHeldByADelete_LocksFilesBeforeTheCounterAndDoesNotDeadlockAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var early = await CompleteUnscannedAsync(org, channel, TestFiles.Text(ClamAvServer.Eicar));
        var late = await CompleteUnscannedAsync(org, channel, TestFiles.Png(900));
        var lateSize = Convert.ToInt64(await ScalarAsync("SELECT size FROM files.files WHERE id = $1", late), System.Globalization.CultureInfo.InvariantCulture);
        // The job claims any due scanning file of the shared database (16 at a time), so files other tests left behind would take the claim and
        // the outcomes of this test; they wait for tomorrow, only these two are due.
        await ExecuteAsync("UPDATE files.files SET scan_next_at = now() + interval '1 day' WHERE status = 'scanning' AND id <> ALL($1)", new[] { early, late });
        using var job = NewScanJob(new InfectedAfterSizeScanner(lateSize));
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);

        // The first batch claims both files and starts their scans; the larger one answers last, so its outcome is applied second.
        await RunBatchAsync(job, connection);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (job.OutcomesReady < 2 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(50, CancellationToken);
        }

        job.OutcomesReady.Should().Be(2);
        (await ScalarAsync("SELECT count(*) FROM files.files WHERE id = ANY($1) AND scan_attempts = 1", new[] { early, late })).Should().Be(2L, "the batch claimed both files of this test");

        // A delete holds the second file, then needs the counter row: the order of a real delete.
        await using var holder = new NpgsqlConnection(_database.SuperuserConnectionString);
        await holder.OpenAsync(CancellationToken);
        await using var holding = await holder.BeginTransactionAsync(CancellationToken);
        await DeleteRowAsync(holder, holding, late);
        var applying = Task.Run(() => RunBatchAsync(job, connection), CancellationToken);
        await Task.Delay(1_500, CancellationToken);
        applying.IsCompleted.Should().BeFalse("the batch waits for the file the delete holds");
        var deleting = Task.Run(
            async () =>
            {
                await using var counter = new NpgsqlCommand("UPDATE files.org_usage SET used_bytes = used_bytes - $2 WHERE org_id = $1", holder, holding);
                counter.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
                counter.Parameters.Add(new NpgsqlParameter<long> { TypedValue = lateSize });
                await counter.ExecuteNonQueryAsync(CancellationToken);
                await holding.CommitAsync(CancellationToken);
            },
            CancellationToken);
        await Task.WhenAll(applying, deleting).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken);

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", early)).Should().Be("rejected");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", late)).Should().Be("deleted");
        (await CountersAsync(org)).Should().Be((0L, 0L));
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task ExpiryBatch_WhenTheLowestOrganizationsCounterIsHeld_WaitsWithoutHoldingAnyOtherCounterAsync()
    {
        var orgs = new List<Guid>();
        var files = new List<Guid>();
        for (var i = 0; i < 12; i++)
        {
            var org = await ProvisionForAsync(Alice);
            orgs.Add(org);
            files.Add((await StartAsync(org, await CreateChannelAsync(org, Alice), Alice, "e.png", 300 + i, "image/png")).FileId);
        }

        orgs.Sort();
        // The counter rows are rewritten from the highest id down, so a statement that visits them in table order meets the highest one first.
        foreach (var org in Enumerable.Reverse(orgs))
        {
            await ExecuteAsync("UPDATE files.org_usage SET used_bytes = used_bytes WHERE org_id = $1", org);
        }
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '30 hours' WHERE id = ANY($1)", files.ToArray());

        // Guard of the lock order. The earlier expiry statement had no guaranteed order (its plan decides), so a deadlock between two expiry batches was
        // unlikely, not excluded; against it this test passed in the runs made (12 organizations, two runs), so it does not prove the old code wrong.
        // ScanBatch_WhenAFileOfALaterOutcome... is the test that fails against the earlier code, with a deadlock.
        // Another batch (or any path that follows the order) holds the lowest counter and takes the others next, in organization order. A batch that
        // takes them in any other order (the files' or a plan's) holds one of them while it waits, and the two deadlock.
        await using var holder = new NpgsqlConnection(_database.SuperuserConnectionString);
        await holder.OpenAsync(CancellationToken);
        await using var holding = await holder.BeginTransactionAsync(CancellationToken);
        await using (var lockFirst = new NpgsqlCommand("SELECT 1 FROM files.org_usage WHERE org_id = $1 FOR UPDATE", holder, holding))
        {
            lockFirst.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = orgs[0] });
            await lockFirst.ExecuteScalarAsync(CancellationToken);
        }

        var expiring = Task.Run(() => RunExpiryAsync(500), CancellationToken);
        await Task.Delay(1_500, CancellationToken);
        expiring.IsCompleted.Should().BeFalse("the batch waits for the lowest counter");
        var rest = Task.Run(
            async () =>
            {
                await using var lockRest = new NpgsqlCommand("SELECT org_id FROM files.org_usage WHERE org_id = ANY($1) ORDER BY org_id FOR UPDATE", holder, holding);
                lockRest.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. orgs.Skip(1)] });
                await lockRest.ExecuteNonQueryAsync(CancellationToken);
                await holding.CommitAsync(CancellationToken);
            },
            CancellationToken);
        await Task.WhenAll(expiring, rest).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken);

        foreach (var org in orgs)
        {
            (await CountersAsync(org)).Should().Be((0L, 0L));
        }

        (await ScalarAsync("SELECT count(*) FROM files.files WHERE id = ANY($1) AND status = 'expired'", files.ToArray())).Should().Be(12L);
    }

    private static async Task DeleteRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid fileId)
    {
        await using var command = new NpgsqlCommand("UPDATE files.files SET status = 'deleted', deleted_at = now() WHERE id = $1", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = fileId });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task RunBatchAsync(FileScanJob job, NpgsqlConnection connection)
    {
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
        await job.AfterCommitAsync(connection, CancellationToken);
    }

    private async Task RunPurgeAsync()
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        var job = new FileObjectPurgeJob(Services.GetRequiredService<IFileStorageProvider>(), TimeProvider.System, new LoggerFactory([Logs]).CreateLogger<FileObjectPurgeJob>());
        // Other tests of the shared database may have files due as well: run until nothing is due (a batch takes 50).
        int handled;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
            await transaction.CommitAsync(CancellationToken);
        }
        while (handled > 0);
    }

    /// <summary>Answers "infected" for every file, the larger ones later, so the outcomes arrive in a known order.</summary>
    private sealed class InfectedAfterSizeScanner(long slowFrom) : Backroom.Modules.Files.Application.Scanning.IFileScanner
    {
        public async Task<Backroom.Modules.Files.Application.Scanning.ScanVerdict> ScanAsync(Stream content, long length, CancellationToken cancellationToken)
        {
            if (length >= slowFrom)
            {
                await Task.Delay(700, cancellationToken);
            }

            return Backroom.Modules.Files.Application.Scanning.ScanVerdict.Infected;
        }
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
