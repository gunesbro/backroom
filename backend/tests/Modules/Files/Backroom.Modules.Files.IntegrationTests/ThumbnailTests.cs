using System.Diagnostics;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using SkiaSharp;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Files.Infrastructure.Thumbnails;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// Thumbnails of images (docs/contracts/phase-2.md, flow 6, steps 3 and 5, and "Server details (step 25, thumbnails)"): the worker's job as the maintenance role over real PostgreSQL and
/// SeaweedFS, the endpoint, the access rules, the delete race and the cleanup.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class ThumbnailTests : AttachmentPlanTestBase
{
    private readonly PostgresDatabase _database;

    public ThumbnailTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
        : base(database, keycloak, storage, scanner)
    {
        _database = database;
    }

    private static readonly byte[] s_photo = TestImages.Quadrants(800, 600, SKEncodedImageFormat.Png);

    [Fact]
    public async Task Job_ForAReadyImage_StoresTwoWebpThumbnailsAndTheEndpointServesThemInlineAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo, name: "secret-holiday.png");
        (await ScalarAsync("SELECT thumbnail_next_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true, "the scan queued the thumbnails");
        (await ThumbnailStatusAsync(org, file, 64, Alice)).Should().Be(HttpStatusCode.NotFound, "nothing is made yet, and the file is usable without");
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect);

        await RunThumbnailJobAsync();

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
        foreach (var (width, expectedWidth, expectedHeight) in new[] { (64, 64, 48), (360, 360, 270) })
        {
            using var json = await GetAsync($"/api/v1/orgs/{org}/files/{file}/thumbnails/{width}", Alice, request => request.Headers.Accept.ParseAdd("application/json"));
            json.StatusCode.Should().Be(HttpStatusCode.OK);
            json.Headers.CacheControl!.NoStore.Should().BeTrue();
            json.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
            var body = await ReadJsonAsync(json);
            var url = new Uri(body["url"]!.GetValue<string>());
            url.AbsoluteUri.Should().NotContain("secret-holiday");
            using var fetched = await StorageClient.GetAsync(url, CancellationToken);
            fetched.StatusCode.Should().Be(HttpStatusCode.OK);
            fetched.Content.Headers.ContentType!.MediaType.Should().Be("image/webp");
            fetched.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
            using var decoded = SKBitmap.Decode(await fetched.Content.ReadAsByteArrayAsync(CancellationToken));
            (decoded.Width, decoded.Height).Should().Be((expectedWidth, expectedHeight));
        }

        using var redirect = await GetAsync($"/api/v1/orgs/{org}/files/{file}/thumbnails/360", Alice);
        redirect.StatusCode.Should().Be(HttpStatusCode.Redirect);
        redirect.Headers.Location.Should().NotBeNull();
        redirect.Headers.CacheControl!.NoStore.Should().BeTrue();
        redirect.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");
        Logs.Entries.Should().NotContain(entry => entry.Contains("secret-holiday", StringComparison.Ordinal), "no file name is ever logged");
    }

    [Fact]
    public async Task Thumbnails_DoNotCountTowardTheQuotaAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var before = await ScalarAsync("SELECT used_bytes FROM files.org_usage WHERE org_id = $1", org);

        await RunThumbnailJobAsync();

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
        (await ScalarAsync("SELECT used_bytes FROM files.org_usage WHERE org_id = $1", org)).Should().Be(before).And.Be((long)s_photo.Length);
    }

    [Fact]
    public async Task Thumbnail_OfAnUnknownSizeOrANonImageOrAnUnknownFile_IsNotFoundAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var photo = await UploadAsync(org, channel, Alice, s_photo);
        var pdf = await UploadAsync(org, channel, Alice, TestFiles.Pdf(), "application/pdf", "doc.pdf");
        await RunThumbnailJobAsync();

        foreach (var size in new[] { 0, 1, 63, 65, 128, 359, 361, 1000, -64 })
        {
            using var unknownSize = await GetAsync($"/api/v1/orgs/{org}/files/{photo}/thumbnails/{size}", Alice);
            unknownSize.StatusCode.Should().Be(HttpStatusCode.NotFound, $"size {size}");
            (await ErrorCodeAsync(unknownSize)).Should().Be("files.not_found");
        }

        (await ThumbnailStatusAsync(org, pdf, 64, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await ThumbnailStatusAsync(org, Guid.NewGuid(), 64, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", pdf)).Should().Be(true, "only images are queued");
    }

    [Fact]
    public async Task Thumbnail_AccessIsCheckedLikeADownloadOnEveryRequestAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var secret = await CreatePrivateChannelAsync(org, Alice, "secret");
        var open = await CreatePrivateChannelAsync(org, Alice, "shared", await AccountAsync(Bob));
        var inSecret = await UploadAsync(org, secret, Alice, s_photo);
        var inOpen = await UploadAsync(org, open, Alice, s_photo);
        var unattached = await UploadAsync(org, open, Alice, s_photo);
        await SendOkAsync(org, secret, Alice, "x", inSecret);
        var openMessage = await SendOkAsync(org, open, Alice, "x", inOpen);
        await RunThumbnailJobAsync();

        (await ThumbnailStatusAsync(org, inSecret, 64, Alice)).Should().Be(HttpStatusCode.Redirect);
        (await ThumbnailStatusAsync(org, inSecret, 64, Bob)).Should().Be(HttpStatusCode.NotFound, "Bob is not a member of the private channel");
        (await ThumbnailStatusAsync(org, inOpen, 64, Bob)).Should().Be(HttpStatusCode.Redirect);
        (await ThumbnailStatusAsync(org, unattached, 64, Bob)).Should().Be(HttpStatusCode.NotFound, "nobody but the uploader sees a file no message carries");
        (await ThumbnailStatusAsync(org, unattached, 64, Alice)).Should().Be(HttpStatusCode.Redirect);
        using (var refused = await GetAsync($"/api/v1/orgs/{org}/files/{inSecret}/thumbnails/64", Bob))
        {
            (await ErrorCodeAsync(refused)).Should().Be("files.not_found", "a refusal looks like an unknown file");
        }

        // Access is asked anew: Bob leaves the shared private channel, and then the message is deleted.
        using (var left = await PostAsync($"/api/v1/orgs/{org}/conversations/{open}/leave", Bob, null))
        {
            left.EnsureSuccessStatusCode();
        }

        (await ThumbnailStatusAsync(org, inOpen, 64, Bob)).Should().Be(HttpStatusCode.NotFound);
        (await ThumbnailStatusAsync(org, inOpen, 64, Alice)).Should().Be(HttpStatusCode.Redirect);
        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{openMessage["id"]!.GetValue<Guid>()}", Alice, null))
        {
            deleted.EnsureSuccessStatusCode();
        }

        (await ThumbnailStatusAsync(org, inOpen, 64, Alice)).Should().Be(HttpStatusCode.NotFound, "the message's files are released with it");
    }

    [Fact]
    public async Task Thumbnail_OfADeletedFile_IsNotFoundAndOfAnotherOrganizationNeverResolvesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var other = await ProvisionForAsync(Bob);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await SendOkAsync(org, channel, Alice, "x", file);
        await RunThumbnailJobAsync();

        (await ThumbnailStatusAsync(other, file, 64, Bob)).Should().Be(HttpStatusCode.NotFound, "the file belongs to another organization");
        (await ThumbnailStatusAsync(org, file, 64, Bob)).Should().Be(HttpStatusCode.NotFound, "Bob is not a member of the organization");
        // Row-level security hides the rows even from a query that names the right organization.
        string? leaked = "unset";
        await InOrganizationAsync(other, async services => leaked = await services.GetRequiredService<IFileStore>().FindThumbnailKeyAsync(org, file, 64, CancellationToken));
        leaked.Should().BeNull();

        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await ThumbnailStatusAsync(org, file, 64, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await ThumbnailStatusAsync(org, file, 360, Alice)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Thumbnail_OfAFileHiddenByThePlanBoundary_IsNotFoundUntilTheLimitIsLiftedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        Limits.Set(org, 14);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var old = await SendOkAsync(org, channel, Alice, "old", file);
        await RunThumbnailJobAsync();
        await AgeAsync(old["id"]!.GetValue<Guid>());
        await SendOkAsync(org, channel, Alice, "new");

        (await ThumbnailStatusAsync(org, file, 64, Alice)).Should().Be(HttpStatusCode.NotFound, "the original message is hidden, so is its thumbnail");

        Limits.Set(org, null);
        (await ThumbnailStatusAsync(org, file, 64, Alice)).Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task HasThumbnail_IsTrueInTheSendAnswerTheLiveEventAndEveryReadOnceTheyExistAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var early = await UploadAsync(org, channel, Alice, s_photo);
        var late = await UploadAsync(org, channel, Alice, s_photo);

        var first = await SendOkAsync(org, channel, Alice, "no thumbnails yet", early);
        first["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeFalse();
        await RunThumbnailJobAsync();
        var second = await SendOkAsync(org, channel, Alice, "after", late);

        second["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeTrue("the file already had its thumbnails when it was attached");
        Live.Posted[^1].Message.Attachments!.Single().HasThumbnail.Should().BeTrue();
        var page = await ListAsync(org, channel, Alice);
        page["items"]!.AsArray().SelectMany(item => item!["attachments"]!.AsArray()).Select(item => item!["hasThumbnail"]!.GetValue<bool>()).Should().OnlyContain(value => value, "reads show the thumbnails of the earlier message too");
    }

    [Fact]
    public async Task Job_WhenTheFileIsDeletedWhileItsThumbnailsAreMade_LeavesNoRowAndNoObjectAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job); // claims and starts the work
        await WaitUntilAsync(() => job.OutcomesReady == 1);

        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent); // while the finished thumbnails wait to be stored
        await RunBatchAsync(job);

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
        await AssertThumbnailObjectsAsync(org, file, exist: false);
        job.PendingWork.Should().Be(0);
    }

    [Fact]
    public async Task Apply_WhenTheRowIsLockedByAnotherTransaction_DoesNotWaitAndStoresTheThumbnailsInALaterRunAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 1);

        await using var holder = new NpgsqlConnection(_database.SuperuserConnectionString);
        await holder.OpenAsync(CancellationToken);
        await using var holding = await holder.BeginTransactionAsync(CancellationToken);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM files.files WHERE id = $1 FOR UPDATE", holder, holding))
        {
            hold.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file });
            await hold.ExecuteScalarAsync(CancellationToken);
        }

        var watch = Stopwatch.StartNew();
        await RunBatchAsync(job);

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "the job never waits for a row someone else holds");
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
        job.OutcomesReady.Should().Be(1, "the outcome is queued again");
        await holding.CommitAsync(CancellationToken);

        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
    }

    [Fact]
    public async Task Job_WhileAWriteToStorageIsSlow_DoesNotDelayAnAttachOrHoldARowLockAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var gate = new TaskCompletionSource();
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>()) { BeforePut = _ => gate.Task };
        using var job = NewThumbnailJob(provider: storage);
        await RunBatchAsync(job);
        await WaitUntilAsync(() => storage.PutsStarted >= 1);

        var watch = Stopwatch.StartNew();
        var sent = await SendOkAsync(org, channel, Alice, "with a file", file);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "no lock is held while the objects are written");
        sent["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeFalse();

        gate.SetResult();
        await WaitUntilAsync(() => job.OutcomesReady == 1);
        await RunBatchAsync(job);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
    }

    [Fact]
    public async Task Delete_WhileTheObjectsAreBeingWritten_LeavesNoObjectAndNoRowAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var gate = new TaskCompletionSource();
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>()) { BeforePut = _ => gate.Task };
        using var job = NewThumbnailJob(provider: storage);
        await RunBatchAsync(job);
        await WaitUntilAsync(() => storage.PutsStarted >= 1);

        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '40 minutes' WHERE id = $1", file);
        await RunPurgeAsync(); // the first purge runs before the write ends
        gate.SetResult();
        await WaitUntilAsync(() => job.OutcomesReady == 1);
        await AssertThumbnailObjectsAsync(org, file, exist: true); // the write came after the purge

        await RunBatchAsync(job); // the file is gone: the job deletes what it wrote

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
        await AssertThumbnailObjectsAsync(org, file, exist: false);
        job.PendingWork.Should().Be(0);
    }

    [Fact]
    public async Task Delete_WhileTheObjectsAreBeingWritten_SchedulesTheSecondPurgeThatCoversAProcessThatDiedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var gate = new TaskCompletionSource();
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>()) { BeforePut = _ => gate.Task };
        var job = NewThumbnailJob(provider: storage);
        await RunBatchAsync(job);
        await WaitUntilAsync(() => storage.PutsStarted >= 1);

        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await ScalarAsync("SELECT final_purge_at > now() + interval '55 minutes' FROM files.files WHERE id = $1", file)).Should().Be(true, "an image without thumbnails is purged a second time an hour after it left");
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '40 minutes' WHERE id = $1", file);
        await RunPurgeAsync();
        gate.SetResult();
        await WaitUntilAsync(() => job.OutcomesReady == 1);
        job.Dispose(); // the process dies before the outcome is applied
        await AssertThumbnailObjectsAsync(org, file, exist: true);

        await ExecuteAsync("UPDATE files.files SET final_purge_at = now() - interval '1 minute' WHERE id = $1", file);
        await RunPurgeAsync();

        await AssertThumbnailObjectsAsync(org, file, exist: false);
        (await ScalarAsync("SELECT object_deleted_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    [Fact]
    public async Task Job_WhenOneFilesWriteFails_StillStoresTheOthersAndGivesTheAttemptBackAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var bad = await UploadAsync(org, channel, Alice, s_photo);
        var good = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        var badKey = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", bad))!;
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>()) { FailWhen = key => key.StartsWith(badKey, StringComparison.Ordinal) };
        using var job = NewThumbnailJob(provider: storage);

        // The outage lasts longer than the three attempts a file gets: the attempt is given back every time.
        for (var round = 0; round < 4; round++)
        {
            await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1 AND thumbnail_next_at IS NOT NULL", bad);
            await RunThumbnailJobAsync(job);
        }

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", good)).Should().Be(2L, "one failing file does not affect the others");
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", bad)).Should().Be(0L);
        (await ScalarAsync("SELECT thumbnail_next_at IS NOT NULL AND thumbnail_attempts < 3 FROM files.files WHERE id = $1", bad)).Should().Be(true, "a storage outage does not use up the attempts");

        storage.FailWhen = _ => false; // the store recovers
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", bad);
        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", bad)).Should().Be(2L);
        await AssertThumbnailObjectsAsync(org, bad, exist: true);
    }

    [Fact]
    public async Task Thumbnail_OfAFileThatIsScanningOrRejected_IsNotFoundEvenWithRowsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var scanning = await UploadAsync(org, channel, Alice, s_photo);
        var rejected = await UploadAsync(org, channel, Alice, TestImages.Quadrants(700, 500, SKEncodedImageFormat.Png));
        await RunThumbnailJobAsync();
        (await ThumbnailStatusAsync(org, scanning, 64, Alice)).Should().Be(HttpStatusCode.Redirect);
        (await ThumbnailStatusAsync(org, rejected, 64, Alice)).Should().Be(HttpStatusCode.Redirect);

        // The rows exist, but the file is not usable in these states: the endpoint refuses like a download.
        await ExecuteAsync("UPDATE files.files SET status = 'scanning' WHERE id = $1", scanning);
        await ExecuteAsync("UPDATE files.files SET status = 'rejected' WHERE id = $1", rejected);

        (await ThumbnailStatusAsync(org, scanning, 64, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await ThumbnailStatusAsync(org, rejected, 360, Alice)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL is the job's own constant with test parameters.")]
    public async Task ClaimQuery_UsesThePartialIndexInsteadOfScanningTheTableAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await UploadAsync(org, channel, Alice, s_photo);
        await using var connection = new NpgsqlConnection(_database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var settings = new NpgsqlCommand("SET LOCAL enable_seqscan = off", connection, transaction))
        {
            await settings.ExecuteNonQueryAsync(CancellationToken);
        }

        await using var explain = new NpgsqlCommand("EXPLAIN (FORMAT TEXT) " + ThumbnailJob.ClaimSql, connection, transaction);
        explain.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
        explain.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 4 });
        explain.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 3 });
        var plan = new StringBuilder();
        await using (var reader = await explain.ExecuteReaderAsync(CancellationToken))
        {
            while (await reader.ReadAsync(CancellationToken))
            {
                plan.AppendLine(reader.GetString(0));
            }
        }

        plan.ToString().Should().Contain("files_thumbnail_due_idx");
    }

    [Fact]
    public async Task Purge_OfAnExpiredImage_RemovesItsThumbnailsTooAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await RunThumbnailJobAsync();
        await AssertThumbnailObjectsAsync(org, file, exist: true);
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = $1", file);

        await RunJobOnceAsync(new FileUploadExpiryJob(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileUploadExpiryJob>.Instance));
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("expired");
        await RunPurgeAsync();

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
        await AssertThumbnailObjectsAsync(org, file, exist: false);
        (await ScalarAsync("SELECT used_bytes FROM files.org_usage WHERE org_id = $1", org)).Should().Be(0L);
    }

    [Fact]
    public async Task Job_ForACorruptImage_LeavesTheFileUsableWithoutThumbnailsAndDoesNotRetryAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png(), name: "broken.png");

        await RunThumbnailJobAsync();

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true, "a damaged image is final");
        (await ScalarAsync("SELECT thumbnail_attempts FROM files.files WHERE id = $1", file)).Should().Be((short)1);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("ready");
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect);
        (await ThumbnailStatusAsync(org, file, 64, Alice)).Should().Be(HttpStatusCode.NotFound);
        Logs.Entries.Should().NotContain(entry => entry.Contains("broken.png", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Job_ForADecompressionBomb_RefusesFromTheHeaderAndDecodesNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var bomb = TestImages.BombPng(10_000, 10_000);
        var file = await UploadAsync(org, channel, Alice, bomb);
        var generator = new CountingGenerator(new SkiaThumbnailGenerator());

        using var job = NewThumbnailJob(generator: generator);
        await RunThumbnailJobAsync(job);

        generator.Generated.Should().Be(0, "an image over 50 megapixels is refused from its header");
        generator.Inspected.Should().Be(1);
        job.BudgetInUse.Should().Be(0);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect, "the file stays usable");
    }

    [Fact]
    public async Task Job_WhenStorageFails_RetriesWithABackoffThreeTimesAndThenGivesUpWithoutTouchingTheFileAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var provider = new FailingReads(Services.GetRequiredService<IFileStorageProvider>());
        using var job = NewThumbnailJob(provider: provider);

        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT thumbnail_attempts FROM files.files WHERE id = $1", file)).Should().Be((short)1);
        (await ScalarAsync("SELECT thumbnail_next_at > now() + interval '90 seconds' FROM files.files WHERE id = $1", file)).Should().Be(true, "the first backoff is 2 minutes");
        var calls = provider.Reads;
        await RunThumbnailJobAsync(job);
        provider.Reads.Should().Be(calls, "not tried again before the backoff ends");

        for (var attempt = 2; attempt <= 3; attempt++)
        {
            await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
            await RunThumbnailJobAsync(job);
            (await ScalarAsync("SELECT thumbnail_attempts FROM files.files WHERE id = $1", file)).Should().Be((short)attempt);
        }

        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true, "the third attempt is the last");
        provider.Reads.Should().Be(3);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("ready");
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
    }

    [Fact]
    public async Task Job_WhenTheStoreRecovers_MakesTheThumbnailsOnTheNextAttemptAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var provider = new FailingReads(Services.GetRequiredService<IFileStorageProvider>());
        using (var failing = NewThumbnailJob(provider: provider))
        {
            await RunThumbnailJobAsync(failing);
        }

        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
        await RunThumbnailJobAsync();

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
    }

    [Fact]
    public async Task Job_EmitsATraceWithIdsAndResultCodesOnlyAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo, name: "private-plans.png");
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == FilesTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                lock (activities)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        await RunThumbnailJobAsync();

        Activity[] seen;
        lock (activities)
        {
            seen = [.. activities];
        }

        var made = seen.Single(activity => activity.OperationName == "files.thumbnail" && Equals(activity.GetTagItem("files.file_id"), file));
        made.GetTagItem("files.thumbnail_result").Should().Be("made");
        made.GetTagItem("files.pixels").Should().Be(800L * 600L);
        seen.Should().Contain(activity => activity.OperationName == "files.thumbnail.apply");
        seen.SelectMany(activity => activity.TagObjects).Select(tag => tag.Value?.ToString()).Should().NotContain(value => value != null && value.Contains("private-plans", StringComparison.Ordinal));
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL comes from the test.")]
    public async Task MaintenanceRole_CannotReadThumbnailKeysOrFileNamesAsync()
    {
        await ProvisionForAsync(Alice);
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);

        foreach (var sql in new[] { "SELECT name FROM files.files LIMIT 1", "SELECT detected_type FROM files.files LIMIT 1", "SELECT storage_key FROM files.thumbnails LIMIT 1", "SELECT width FROM files.thumbnails LIMIT 1" })
        {
            await using var denied = new NpgsqlCommand(sql, connection);
            var failure = await Assert.ThrowsAsync<PostgresException>(async () => await denied.ExecuteScalarAsync(CancellationToken));
            failure.SqlState.Should().Be("42501", sql);
        }

        await using var allowed = new NpgsqlCommand("SELECT thumbnail_next_at, thumbnail_attempts, ready_at, kind FROM files.files LIMIT 1", connection);
        await allowed.ExecuteScalarAsync(CancellationToken);
    }

    [Fact]
    public async Task Delete_OfACompletedFileWithinADay_SchedulesTheSecondPurgeThatRemovesAnObjectAPutBroughtBackAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await ScalarAsync("SELECT final_purge_at = created_at + interval '24 hours' FROM files.files WHERE id = $1", file)).Should().Be(true);
        var key = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", file))!;
        var provider = Services.GetRequiredService<IFileStorageProvider>().ForOrganization(org);

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '40 minutes', final_purge_at = now() - interval '40 minutes' + interval '24 hours' WHERE id = $1", file);
        await RunPurgeAsync();
        (await ScalarAsync("SELECT first_purged_at IS NOT NULL AND object_deleted_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true, "a late PUT may still come");
        (await provider.GetSizeAsync(key, CancellationToken)).Should().BeNull();

        await PutObjectDirectlyAsync(org, file, s_photo); // the late PUT through the old upload URL
        (await provider.GetSizeAsync(key, CancellationToken)).Should().NotBeNull();
        await RunPurgeAsync();
        (await provider.GetSizeAsync(key, CancellationToken)).Should().NotBeNull("the second purge is not due yet");

        await ExecuteAsync("UPDATE files.files SET final_purge_at = now() - interval '1 minute' WHERE id = $1", file);
        await RunPurgeAsync();

        (await provider.GetSizeAsync(key, CancellationToken)).Should().BeNull();
        (await ScalarAsync("SELECT object_deleted_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    [Fact]
    public async Task Delete_OfAnImageWithThumbnailsWithinADay_SecondPurgeRemovesThumbnailObjectsAPutBroughtBackAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await RunThumbnailJobAsync();
        await AssertThumbnailObjectsAsync(org, file, exist: true);
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        var key = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", file))!;
        var storage = Services.GetRequiredService<IFileStorageProvider>().ForOrganization(org);

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '40 minutes' WHERE id = $1", file);
        await RunPurgeAsync();
        await AssertThumbnailObjectsAsync(org, file, exist: false);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);

        foreach (var width in ThumbnailSizes.All)
        {
            await storage.PutAsync(ThumbnailSizes.Key(key, width), new byte[] { 1, 2, 3 }, "image/webp", CancellationToken); // written again after the first purge
        }

        await ExecuteAsync("UPDATE files.files SET final_purge_at = now() - interval '1 minute' WHERE id = $1", file);
        await RunPurgeAsync();

        await AssertThumbnailObjectsAsync(org, file, exist: false);
        (await ScalarAsync("SELECT object_deleted_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    [Fact]
    public async Task Rejection_WithinADay_SchedulesTheSecondPurgeThatRemovesAnObjectAPutBroughtBackAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var upload = await StartAsync(org, channel, Alice, "bad.txt", Encoding.UTF8.GetByteCount(ClamAvServer.Eicar), "text/plain");
        using (var put = await PutAsync(upload, TestFiles.Text(ClamAvServer.Eicar)))
        {
            put.EnsureSuccessStatusCode();
        }

        using (var completed = await CompleteAsync(org, upload.FileId, Alice))
        {
            completed.EnsureSuccessStatusCode();
        }

        await RunScanJobAsync();
        var file = upload.FileId;
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("rejected");
        (await ScalarAsync("SELECT final_purge_at = created_at + interval '24 hours' AND first_purged_at IS NOT NULL AND object_deleted_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
        var key = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", file))!;
        var provider = Services.GetRequiredService<IFileStorageProvider>().ForOrganization(org);
        (await provider.GetSizeAsync(key, CancellationToken)).Should().BeNull("the scan job deleted it");

        await PutObjectDirectlyAsync(org, file, TestFiles.Text(ClamAvServer.Eicar)); // the object comes back through the still valid upload URL
        await ExecuteAsync("UPDATE files.files SET final_purge_at = now() - interval '1 minute' WHERE id = $1", file);
        await RunPurgeAsync();

        (await provider.GetSizeAsync(key, CancellationToken)).Should().BeNull();
        (await ScalarAsync("SELECT object_deleted_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    private ThumbnailJob NewThumbnailJob(IFileStorageProvider? provider = null, IThumbnailGenerator? generator = null) =>
        new(provider ?? Services.GetRequiredService<IFileStorageProvider>(), generator ?? new SkiaThumbnailGenerator(), TimeProvider.System, new LoggerFactory([Logs]).CreateLogger<ThumbnailJob>());

    private async Task RunThumbnailJobAsync(ThumbnailJob? existing = null)
    {
        using var created = existing is null ? NewThumbnailJob() : null;
        var job = existing ?? created!;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var handled = await RunBatchAsync(job);
            if (handled == 0 && job.PendingWork == 0)
            {
                return;
            }

            await Task.Delay(50, CancellationToken);
        }

        Assert.Fail("The thumbnail job did not become idle.");
    }

    private async Task<int> RunBatchAsync(ThumbnailJob job)
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        var handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
        await job.AfterCommitAsync(connection, CancellationToken);
        return handled;
    }

    private async Task RunPurgeAsync() =>
        await RunJobOnceAsync(new FileObjectPurgeJob(Services.GetRequiredService<IFileStorageProvider>(), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileObjectPurgeJob>.Instance));

    private async Task RunJobOnceAsync(IMaintenanceJob job)
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "The condition did not become true in time.");
            await Task.Delay(25, CancellationToken);
        }
    }

    private async Task<HttpStatusCode> ThumbnailStatusAsync(Guid organizationId, Guid fileId, int size, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/files/{fileId}/thumbnails/{size}", username);
        return response.StatusCode;
    }

    private Task<HttpResponseMessage> GetAsync(string path, string username, Action<HttpRequestMessage> configure) =>
        SendAsync(HttpMethod.Get, path, username, null, configure);

    private async Task AssertThumbnailObjectsAsync(Guid org, Guid file, bool exist)
    {
        var key = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", file))!;
        var provider = Services.GetRequiredService<IFileStorageProvider>().ForOrganization(org);
        foreach (var width in ThumbnailSizes.All)
        {
            var size = await provider.GetSizeAsync(ThumbnailSizes.Key(key, width), CancellationToken);
            (size is not null).Should().Be(exist, $"the {width} pixel thumbnail object");
        }
    }

    private sealed class CountingGenerator(IThumbnailGenerator inner) : IThumbnailGenerator
    {
        private int _inspected;
        private int _generated;

        public int Inspected => _inspected;

        public int Generated => _generated;

        public ThumbnailInspection Inspect(ReadOnlyMemory<byte> source)
        {
            Interlocked.Increment(ref _inspected);
            return inner.Inspect(source);
        }

        public ThumbnailResult Generate(ReadOnlyMemory<byte> source)
        {
            Interlocked.Increment(ref _generated);
            return inner.Generate(source);
        }
    }

    /// <summary>A storage whose writes can be held back or made to fail, for the writes of thumbnails.</summary>
    private sealed class PutHooks(IFileStorageProvider inner) : IFileStorageProvider
    {
        private int _putsStarted;

        public Func<CancellationToken, Task>? BeforePut { get; set; }

        public Func<string, bool> FailWhen { get; set; } = _ => false;

        public int PutsStarted => _putsStarted;

        public IFileStorage ForOrganization(Guid organizationId) => new Storage(inner.ForOrganization(organizationId), this);

        private sealed class Storage(IFileStorage inner, PutHooks hooks) : IFileStorage
        {
            public Task<PresignedUpload> CreateUploadAsync(string key, long size, string contentType, string contentDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateUploadAsync(key, size, contentType, contentDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateDownloadUrlAsync(string key, string contentType, bool overrideDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateDownloadUrlAsync(key, contentType, overrideDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateThumbnailUrlAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken) => inner.CreateThumbnailUrlAsync(key, expiresAt, cancellationToken);

            public async Task PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref hooks._putsStarted);
                if (hooks.BeforePut is { } before)
                {
                    await before(cancellationToken);
                }

                if (hooks.FailWhen(key))
                {
                    throw new IOException("The store refuses writes.");
                }

                await inner.PutAsync(key, content, contentType, cancellationToken);
            }

            public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) => inner.GetSizeAsync(key, cancellationToken);

            public Task<int> ReadStartAsync(string key, Memory<byte> buffer, CancellationToken cancellationToken) => inner.ReadStartAsync(key, buffer, cancellationToken);

            public Task<T> ReadAsync<T>(string key, Func<Stream, Task<T>> consume, CancellationToken cancellationToken) => inner.ReadAsync(key, consume, cancellationToken);

            public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
        }
    }

    /// <summary>A storage whose reads fail (the store is down), counting the attempts.</summary>
    private sealed class FailingReads(IFileStorageProvider inner) : IFileStorageProvider
    {
        private int _reads;

        public int Reads => _reads;

        public IFileStorage ForOrganization(Guid organizationId) => new Storage(inner.ForOrganization(organizationId), () => Interlocked.Increment(ref _reads));

        private sealed class Storage(IFileStorage inner, Action count) : IFileStorage
        {
            public Task<PresignedUpload> CreateUploadAsync(string key, long size, string contentType, string contentDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateUploadAsync(key, size, contentType, contentDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateDownloadUrlAsync(string key, string contentType, bool overrideDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateDownloadUrlAsync(key, contentType, overrideDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateThumbnailUrlAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken) => inner.CreateThumbnailUrlAsync(key, expiresAt, cancellationToken);

            public Task PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) => inner.PutAsync(key, content, contentType, cancellationToken);

            public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) => inner.GetSizeAsync(key, cancellationToken);

            public Task<int> ReadStartAsync(string key, Memory<byte> buffer, CancellationToken cancellationToken) => inner.ReadStartAsync(key, buffer, cancellationToken);

            public Task<T> ReadAsync<T>(string key, Func<Stream, Task<T>> consume, CancellationToken cancellationToken)
            {
                count();
                throw new IOException("The store is down.");
            }

            public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
        }
    }
}
