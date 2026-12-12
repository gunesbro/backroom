using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Files.Infrastructure;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Files.Infrastructure.Migrations;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The file quota (docs/contracts/phase-2.md, flow 12, "File quota" and "Server details (step 24)"): the reservation at upload start, its move to
/// used bytes at completion, and every way the bytes are freed, each exactly once. The counters always equal what the files table says.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class FileQuotaTests : AttachmentPlanTestBase
{
    private readonly PostgresDatabase _database;

    public FileQuotaTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
        : base(database, keycloak, storage, scanner)
    {
        _database = database;
    }

    private const long Png = 600;

    [Fact]
    public async Task UploadStart_WhenQuotaNull_IsUnlimitedButStillReservesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        using var response = await StartUploadAsync(org, Alice, new { conversationId = channel, name = "a.png", size = 5_000, contentType = "image/png" });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(response)).AsObject().ContainsKey("usage").Should().BeFalse("without a quota there is no usage to show");
        (await CountersAsync(org)).Should().Be((0L, 5_000L), "reservations are tracked without a quota, so a quota set later starts from correct numbers");
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task UploadStart_WhenUsageRowMissing_CreatesItAndEnforcesTheQuotaAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 1_000);
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);

        using var over = await StartUploadAsync(org, Alice, new { conversationId = channel, name = "a.png", size = 1_001, contentType = "image/png" });
        using var within = await StartUploadAsync(org, Alice, new { conversationId = channel, name = "b.png", size = 1_000, contentType = "image/png" });

        over.StatusCode.Should().Be(HttpStatusCode.Conflict);
        within.StatusCode.Should().Be(HttpStatusCode.Created);
        (await CountersAsync(org)).Should().Be((0L, 1_000L));
    }

    [Fact]
    public async Task UploadStart_WhenOverQuota_ReturnsQuotaExceededWithUsageAndChangesNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 1_000);
        (await StartRawAsync(org, channel, 700)).Dispose();
        var before = await ScalarAsync("SELECT count(*) FROM files.files WHERE org_id = $1", org);
        var brakeBytes = await ScalarAsync("SELECT COALESCE(sum(bytes), 0) FROM files.upload_days WHERE org_id = $1", org);

        using var response = await StartRawAsync(org, channel, 301);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await ReadJsonAsync(response);
        body["code"]!.GetValue<string>().Should().Be("files.quota_exceeded");
        body["usedBytes"]!.GetValue<long>().Should().Be(700);
        body["quotaBytes"]!.GetValue<long>().Should().Be(1_000);
        (await ScalarAsync("SELECT count(*) FROM files.files WHERE org_id = $1", org)).Should().Be(before, "no row is written");
        (await ScalarAsync("SELECT COALESCE(sum(bytes), 0) FROM files.upload_days WHERE org_id = $1", org)).Should().Be(brakeBytes, "the refusal rolls back the brakes' counting too");
        (await CountersAsync(org)).Should().Be((0L, 700L));
    }

    [Fact]
    public async Task UploadStart_WhenQuotaIsSet_ReturnsTheUsageIncludingTheNewUploadAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 10_000);
        (await StartRawAsync(org, channel, 1_000)).Dispose();

        using var response = await StartRawAsync(org, channel, 500);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var usage = (await ReadJsonAsync(response))["usage"]!;
        usage["usedBytes"]!.GetValue<long>().Should().Be(1_500);
        usage["quotaBytes"]!.GetValue<long>().Should().Be(10_000);
    }

    [Fact]
    public async Task UploadStart_WhenConcurrentUploadsExceedTheQuota_OnlyTheOnesThatFitSucceedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 1_000);
        (await GetAsync($"/api/v1/orgs/{org}", Alice)).Dispose(); // signs in once, so the tasks below share the token

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            using var response = await StartRawAsync(org, channel, 300);
            return response.StatusCode;
        }));

        results.Count(code => code == HttpStatusCode.Created).Should().Be(3);
        results.Count(code => code == HttpStatusCode.Conflict).Should().Be(9);
        (await CountersAsync(org)).Should().Be((0L, 900L));
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task UploadStart_AcrossOrganizations_DoesNotShareTheQuotaAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var second = await ProvisionForAsync(Alice);
        var firstChannel = await CreateChannelAsync(first, Alice);
        var secondChannel = await CreateChannelAsync(second, Alice);
        Limits.Set(first, null, 500);
        Limits.Set(second, null, 500);
        (await StartRawAsync(first, firstChannel, 500)).Dispose();

        using var full = await StartRawAsync(first, firstChannel, 1);
        using var other = await StartRawAsync(second, secondChannel, 500);

        full.StatusCode.Should().Be(HttpStatusCode.Conflict);
        other.StatusCode.Should().Be(HttpStatusCode.Created);
        (await CountersAsync(first)).Should().Be((0L, 500L));
        (await CountersAsync(second)).Should().Be((0L, 500L));
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task UsageRows_AreVisibleOnlyInsideTheirOwnOrganizationAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var second = await ProvisionForAsync(Alice);
        var firstChannel = await CreateChannelAsync(first, Alice);
        (await StartRawAsync(first, firstChannel, 123)).Dispose();

        await using var connection = new NpgsqlConnection(_database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        await using (var none = new NpgsqlCommand("SELECT count(*) FROM files.org_usage", connection))
        {
            (await none.ExecuteScalarAsync(CancellationToken)).Should().Be(0L, "without an organization context no row is visible");
        }

        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var enter = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction))
        {
            enter.Parameters.Add(new NpgsqlParameter<string> { TypedValue = second.ToString() });
            await enter.ExecuteNonQueryAsync(CancellationToken);
        }

        await using var other = new NpgsqlCommand("SELECT count(*) FROM files.org_usage WHERE org_id = $1", connection, transaction);
        other.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = first });
        (await other.ExecuteScalarAsync(CancellationToken)).Should().Be(0L, "another organization's row stays hidden");
    }

    [Fact]
    public async Task Complete_MovesTheBytesFromReservedToUsedOnceEvenWhenRepeatedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var upload = await StartAsync(org, channel, Alice, "a.png", Png, "image/png");
        (await CountersAsync(org)).Should().Be((0L, Png));
        using (var put = await PutAsync(upload, TestFiles.Png())) { put.EnsureSuccessStatusCode(); }

        using var first = await CompleteAsync(org, upload.FileId, Alice);
        using var again = await CompleteAsync(org, upload.FileId, Alice);

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        again.StatusCode.Should().Be(HttpStatusCode.OK);
        (await CountersAsync(org)).Should().Be((Png, 0L));
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task Complete_WhenTheSizeDiffers_KeepsTheReservationUntilTheUploadIsRepeatedOrExpiresAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var upload = await StartAsync(org, channel, Alice, "a.png", Png, "image/png");
        await PutObjectDirectlyAsync(org, upload.FileId, TestFiles.Png(100));

        using var refused = await CompleteAsync(org, upload.FileId, Alice);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(refused)).Should().Be("files.upload_incomplete");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", upload.FileId)).Should().Be("pending", "the upload can be repeated while its URL is valid");
        (await CountersAsync(org)).Should().Be((0L, Png), "the file still holds its reservation: it can complete later, or expires");

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = $1", upload.FileId);
        await RunExpiryAsync();
        (await CountersAsync(org)).Should().Be((0L, 0L));
    }

    [Fact]
    public async Task Scan_WhenTheFileIsRejected_FreesItsBytesOnceAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var infected = TestFiles.Text(ClamAvServer.Eicar);
        var upload = await StartAsync(org, channel, Alice, "x.txt", infected.Length, "text/plain");
        using (var put = await PutAsync(upload, infected)) { put.EnsureSuccessStatusCode(); }
        (await CompleteAsync(org, upload.FileId, Alice)).Dispose();
        (await CountersAsync(org)).Should().Be((infected.Length, 0L));

        await RunScanJobAsync();
        await RunScanJobAsync();

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", upload.FileId)).Should().Be("rejected");
        (await CountersAsync(org)).Should().Be((0L, 0L));
    }

    [Fact]
    public async Task DeleteFile_FreesTheQuotaAtOnceInEachStateAndASecondDeleteChangesNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var pending = await StartAsync(org, channel, Alice, "p.png", Png, "image/png");
        var scanning = await StartAsync(org, channel, Alice, "s.png", Png, "image/png");
        using (var put = await PutAsync(scanning, TestFiles.Png())) { put.EnsureSuccessStatusCode(); }
        (await CompleteAsync(org, scanning.FileId, Alice)).Dispose();
        var ready = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var attached = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", attached);
        (await CountersAsync(org)).Should().Be((3 * Png, Png));

        (await DeleteFileAsync(org, pending.FileId, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await CountersAsync(org)).Should().Be((3 * Png, 0L));
        (await DeleteFileAsync(org, scanning.FileId, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await DeleteFileAsync(org, ready, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await DeleteFileAsync(org, attached, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await CountersAsync(org)).Should().Be((0L, 0L));

        (await DeleteFileAsync(org, ready, Alice)).Should().Be(HttpStatusCode.NotFound);
        await RunScanJobAsync(); // the scan outcome of the deleted scanning file finds nothing to change
        (await CountersAsync(org)).Should().Be((0L, 0L));
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task DeleteMessage_FreesTheBytesOfItsFilesInTheSameTransactionAndAFileDeleteAfterwardsChangesNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var first = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var second = await UploadAsync(org, channel, Alice, TestFiles.Png(900));
        var keep = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, channel, Alice, "x", first, second);
        await SendOkAsync(org, channel, Alice, "y", keep);
        (await CountersAsync(org)).Should().Be((Png + 900 + Png, 0L));

        using var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}", Alice, null);

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountersAsync(org)).Should().Be((Png, 0L));
        (await DeleteFileAsync(org, first, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await CountersAsync(org)).Should().Be((Png, 0L));
        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task ExpiryJob_ReleasesReservedAndUsedBytesOfExpiredUploadsOnceAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var other = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var otherChannel = await CreateChannelAsync(other, Alice);
        var pending = await StartAsync(org, channel, Alice, "p.png", Png, "image/png");
        var ready = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var attached = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", attached);
        var fresh = await StartAsync(org, channel, Alice, "f.png", 77, "image/png");
        var otherPending = await StartAsync(other, otherChannel, Alice, "o.png", 55, "image/png");
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = ANY($1)", new[] { pending.FileId, ready, attached, otherPending.FileId });

        await RunExpiryAsync();
        await RunExpiryAsync();

        (await CountersAsync(org)).Should().Be((Png, 77L), "the attached file stays used, the fresh upload stays reserved");
        (await CountersAsync(other)).Should().Be((0L, 0L));
        fresh.Should().NotBeNull();
        await AssertCountersMatchFilesAsync(org);
        await AssertCountersMatchFilesAsync(other);
    }

    [Fact]
    public async Task LoweredQuota_DeletesNothingAndRefusesNewUploadsUntilUsageFallsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 10_000);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", file);

        Limits.Set(org, null, 100);

        using var refused = await StartRawAsync(org, channel, 1);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await ReadJsonAsync(refused);
        body["usedBytes"]!.GetValue<long>().Should().Be(Png);
        body["quotaBytes"]!.GetValue<long>().Should().Be(100);
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect, "nothing was deleted");
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        using var allowed = await StartRawAsync(org, channel, 100);
        allowed.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task HiddenFiles_StillCountTowardTheQuotaAreRefusedForDownloadAndStayInThePersonalDataAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, 14, 1_000);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var old = await SendOkAsync(org, channel, Alice, "old", file);
        await AgeAsync(old["id"]!.GetValue<Guid>());
        await SendOkAsync(org, channel, Alice, "new");

        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.NotFound, "the original message is hidden by the plan, so is the file");
        (await CountersAsync(org)).Should().Be((Png, 0L), "a hidden file still counts");
        using var refused = await StartRawAsync(org, channel, 401);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var aliceId = await AccountAsync(Alice);
        var own = await InOrganizationResultAsync(org, services => services.GetRequiredService<IPersonalDataSource>()
            .ListOwnFilesAsync(aliceId, Guid.Empty, 100, CancellationToken));
        own.Select(entry => entry.FileId).Should().Equal(file);
        own[0].MessageId.Should().Be(old["id"]!.GetValue<Guid>());

        Limits.Set(org, null, 1_000);
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect, "lifting the limit shows it again");
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task PersonalDataSource_ListsOnlyTheAccountsOwnExistingFilesOfItsOrganizationAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var otherOrg = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var channel = await CreateChannelAsync(org, Alice);
        var otherChannel = await CreateChannelAsync(otherOrg, Alice);
        await JoinChannelAsync(org, channel, Bob);
        var mine = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var deleted = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await UploadAsync(org, channel, Bob, TestFiles.Png());
        await UploadAsync(otherOrg, otherChannel, Alice, TestFiles.Png());
        (await DeleteFileAsync(org, deleted, Alice)).Should().Be(HttpStatusCode.NoContent);
        var alice = await AccountAsync(Alice);

        var found = await InOrganizationResultAsync(org, services => services.GetRequiredService<IPersonalDataSource>()
            .ListOwnFilesAsync(alice, Guid.Empty, 100, CancellationToken));

        found.Select(entry => entry.FileId).Should().Equal(mine);
    }

    [Fact]
    public async Task Counters_AfterAMixedSequence_EqualTheSumOverTheFilesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 50_000);
        var kept = await UploadAsync(org, channel, Alice, TestFiles.Png(700));
        var message = await SendOkAsync(org, channel, Alice, "a", kept);
        var dropped = await UploadAsync(org, channel, Alice, TestFiles.Png(800));
        var droppedMessage = await SendOkAsync(org, channel, Alice, "b", dropped);
        var readyOnly = await UploadAsync(org, channel, Alice, TestFiles.Png(900));
        var pending = await StartAsync(org, channel, Alice, "p.png", 1_100, "image/png");
        var expiring = await StartAsync(org, channel, Alice, "e.png", 1_200, "image/png");
        var infected = TestFiles.Text(ClamAvServer.Eicar);
        var bad = await StartAsync(org, channel, Alice, "x.txt", infected.Length, "text/plain");
        using (var put = await PutAsync(bad, infected)) { put.EnsureSuccessStatusCode(); }
        (await CompleteAsync(org, bad.FileId, Alice)).Dispose();
        await RunScanJobAsync();
        (await StartRawAsync(org, channel, 1_000_000)).Dispose(); // refused: changes nothing
        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{droppedMessage["id"]!.GetValue<Guid>()}", Alice, null)) { deleted.EnsureSuccessStatusCode(); }
        (await DeleteFileAsync(org, pending.FileId, Alice)).Should().Be(HttpStatusCode.NoContent);
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = ANY($1)", new[] { expiring.FileId, readyOnly });
        await RunExpiryAsync();
        await RunExpiryAsync();

        (await CountersAsync(org)).Should().Be((700L, 0L));
        await AssertCountersMatchFilesAsync(org);
        message.Should().NotBeNull();
        kept.Should().NotBeEmpty();
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL is the migration's own constant text.")]
    public async Task MigrationBackfill_ComputesTheStartingNumbersFromTheExistingFilesAndIsRepeatableAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var attached = await UploadAsync(org, channel, Alice, TestFiles.Png(700));
        await SendOkAsync(org, channel, Alice, "x", attached);
        await UploadAsync(org, channel, Alice, TestFiles.Png(800));
        await StartAsync(org, channel, Alice, "p.png", 1_100, "image/png");
        var deleted = await UploadAsync(org, channel, Alice, TestFiles.Png(900));
        (await DeleteFileAsync(org, deleted, Alice)).Should().Be(HttpStatusCode.NoContent);
        await ExecuteAsync("DELETE FROM files.org_usage WHERE org_id = $1", org);

        for (var run = 0; run < 2; run++)
        {
            await using var migrator = new NpgsqlConnection(_database.MigratorConnectionString);
            await migrator.OpenAsync(CancellationToken);
            await using var transaction = await migrator.BeginTransactionAsync(CancellationToken);
            await using var backfill = new NpgsqlCommand(OrganizationDataMigrationExtensions.OrganizationDataSqlText(FilesDbContext.Schema, AddFileQuota.Tables, AddFileQuota.BackfillSql), migrator, transaction);
            await backfill.ExecuteNonQueryAsync(CancellationToken);
            await transaction.CommitAsync(CancellationToken);
            (await CountersAsync(org)).Should().Be((1_500L, 1_100L));
        }

        await AssertCountersMatchFilesAsync(org);
    }

    [Fact]
    public async Task MaintenanceRole_CanChangeTheCountersButStillCannotReadNamesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);

        await using (var counters = new NpgsqlCommand("UPDATE files.org_usage SET used_bytes = used_bytes, reserved_bytes = reserved_bytes WHERE org_id = $1", connection))
        {
            counters.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
            await counters.ExecuteNonQueryAsync(CancellationToken);
        }

        await using var denied = new NpgsqlCommand("SELECT name FROM files.files LIMIT 1", connection);
        var failure = await Assert.ThrowsAsync<PostgresException>(async () => await denied.ExecuteScalarAsync(CancellationToken));
        failure.SqlState.Should().Be("42501");
    }

    [Fact]
    public async Task Provisioning_CreatesTheUsageRowAsync()
    {
        var org = await ProvisionForAsync(Alice);

        (await ScalarAsync("SELECT count(*) FROM files.org_usage WHERE org_id = $1 AND used_bytes = 0 AND reserved_bytes = 0", org)).Should().Be(1L);
        (await InOrganizationResultAsync(org, services => services.GetRequiredService<IOrganizationFileUsage>().GetCountedBytesAsync(CancellationToken))).Should().Be(0L);
    }

    [Fact]
    public async Task UploadStart_ReportsItsDurationWithTheReservationAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, null, 10_000_000_000);
        (await GetAsync($"/api/v1/orgs/{org}", Alice)).Dispose();
        (await StartRawAsync(org, channel, 10)).Dispose(); // warm up
        var timings = new List<double>();
        for (var run = 0; run < 25; run++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            using var response = await StartRawAsync(org, channel, 10);
            watch.Stop();
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            timings.Add(watch.Elapsed.TotalMilliseconds);
        }

        var reserve = new List<double>();
        for (var run = 0; run < 200; run++)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await InOrganizationAsync(org, services => services.GetRequiredService<IFileQuotaStore>().TryReserveAsync(org, 10, 10_000_000_000, CancellationToken));
            watch.Stop();
            reserve.Add(watch.Elapsed.TotalMilliseconds);
        }

        timings.Sort();
        reserve.Sort();
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "file-quota-perf.txt"),
            $"upload start with reservation (HTTP, in process, quota set): p50 {timings[12]:F1} ms, p95 {timings[23]:F1} ms, max {timings[^1]:F1} ms; " +
            $"reservation transaction alone (begin, upsert, conditional update, commit): p50 {reserve[100]:F2} ms, p95 {reserve[190]:F2} ms" + Environment.NewLine);
    }

    private Task<HttpResponseMessage> StartRawAsync(Guid org, Guid channel, long size) =>
        StartUploadAsync(org, Alice, new { conversationId = channel, name = "f.png", size, contentType = "image/png" });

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

    /// <summary>The invariant: used = sizes of scanning, ready and attached files; reserved = sizes of pending files.</summary>
    private async Task AssertCountersMatchFilesAsync(Guid org)
    {
        var used = Convert.ToInt64(await ScalarAsync("SELECT COALESCE(sum(size) FILTER (WHERE status IN ('scanning', 'ready', 'attached')), 0) FROM files.files WHERE org_id = $1", org), System.Globalization.CultureInfo.InvariantCulture);
        var reserved = Convert.ToInt64(await ScalarAsync("SELECT COALESCE(sum(size) FILTER (WHERE status = 'pending'), 0) FROM files.files WHERE org_id = $1", org), System.Globalization.CultureInfo.InvariantCulture);
        (await CountersAsync(org)).Should().Be((used, reserved));
    }

    private async Task RunExpiryAsync()
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await new FileUploadExpiryJob(TimeProvider.System, NullLogger<FileUploadExpiryJob>.Instance).RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
    }

    private async Task<T> InOrganizationResultAsync<T>(Guid organizationId, Func<IServiceProvider, Task<T>> work)
    {
        T result = default!;
        await InOrganizationAsync(organizationId, async services => result = await work(services));
        return result;
    }
}
