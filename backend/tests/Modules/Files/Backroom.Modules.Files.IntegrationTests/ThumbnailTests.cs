using System.Diagnostics;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using SkiaSharp;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Files.Infrastructure.Thumbnails;
using Backroom.Modules.Messaging.Application.Attachments;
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
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job); // claims and starts the work
        await WaitUntilAsync(() => job.OutcomesReady == 1);

        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent); // while the finished thumbnails wait to be stored
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.PendingWork == 0);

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
        await ParkOtherOrganizationsAsync(org);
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
        await ParkOtherOrganizationsAsync(org);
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
        await ParkOtherOrganizationsAsync(org);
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
        await WaitUntilAsync(() => job.PendingWork == 0);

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
        await ParkOtherOrganizationsAsync(org);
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
        await ParkOtherOrganizationsAsync(org);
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
    public async Task Delete_OfAMessageWithSeveralImages_DuringAnApply_WaitsForItAndNeverDeadlocksAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var files = new List<Guid>();
        for (var index = 0; index < 4; index++)
        {
            files.Add(await UploadAsync(org, channel, Alice, TestImages.Quadrants(600 + (index * 10), 400, SKEncodedImageFormat.Png)));
        }

        var message = await SendOkAsync(org, channel, Alice, "pictures", [.. files]);
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 4);

        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await job.RunBatchAsync(connection, transaction, CancellationToken); // the apply holds the four rows
        var deleting = SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{message["id"]!.GetValue<Guid>()}", Alice, null);
        await Task.Delay(1000, CancellationToken);
        deleting.IsCompleted.Should().BeFalse("the delete waits for the short apply transaction");
        await transaction.CommitAsync(CancellationToken);
        await job.AfterCommitAsync(connection, CancellationToken);

        using var response = await deleting.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);
        response.IsSuccessStatusCode.Should().BeTrue("a delete never meets a deadlock with the apply");
        (await ScalarAsync("SELECT count(*) FROM files.files WHERE id = ANY($1) AND status = 'deleted'", files.ToArray())).Should().Be(4L);
    }

    [Fact]
    public async Task Attach_DuringAnApply_ReportsHasThumbnailInTheAnswerAndTheLiveEventAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 1);

        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await job.RunBatchAsync(connection, transaction, CancellationToken);
        var sending = SendOkAsync(org, channel, Alice, "with the picture", file);
        await Task.Delay(1000, CancellationToken);
        sending.IsCompleted.Should().BeFalse("the attach waits for the row the apply holds");
        await transaction.CommitAsync(CancellationToken);
        await job.AfterCommitAsync(connection, CancellationToken);

        var sent = await sending.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken);

        sent["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeTrue("the probe runs after the wait, so it sees the rows the apply committed");
        Live.Posted[^1].Message.Attachments!.Single().HasThumbnail.Should().BeTrue();
        (await ReadyEventsAsync(org)).Should().BeEmpty("the apply saw an unattached file: nobody needs telling, the attach found the rows itself");
    }

    [Fact]
    public async Task Job_BeforeTheClaimCommits_StartsNoWorkAndARolledBackClaimLeavesNothingBehindAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>());
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob(provider: storage);

        await using (var connection = NewMaintenanceConnection())
        {
            await connection.OpenAsync(CancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            (await job.RunBatchAsync(connection, transaction, CancellationToken)).Should().Be(1);
            await Task.Delay(500, CancellationToken);
            storage.ReadsStarted.Should().Be(0, "nothing is read before the claim has committed");
            await transaction.RollbackAsync(CancellationToken);
        }

        await Task.Delay(500, CancellationToken);
        storage.ReadsStarted.Should().Be(0, "a rolled back claim never starts");
        (await ScalarAsync("SELECT thumbnail_attempts FROM files.files WHERE id = $1", file)).Should().Be((short)0);

        await RunThumbnailJobAsync(job);
        storage.ReadsStarted.Should().Be(1, "the small image is read once");
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
    }

    [Fact]
    public async Task Apply_WithManyLockedRows_KeepsEveryOutcomeAndDoesNotCountThemAsWorkAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var files = new List<Guid>();
        for (var index = 0; index < 4; index++)
        {
            files.Add(await UploadAsync(org, channel, Alice, TestImages.Quadrants(500 + (index * 10), 300, SKEncodedImageFormat.Png)));
        }

        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 4);

        await using var holder = new NpgsqlConnection(_database.SuperuserConnectionString);
        await holder.OpenAsync(CancellationToken);
        await using var holding = await holder.BeginTransactionAsync(CancellationToken);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM files.files WHERE id = ANY($1) FOR UPDATE", holder, holding))
        {
            hold.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. files] });
            await hold.ExecuteScalarAsync(CancellationToken);
        }

        for (var run = 0; run < 12; run++)
        {
            (await RunBatchAsync(job)).Should().Be(0, "skipped outcomes are not work done");
            job.OutcomesReady.Should().Be(4, "every outcome is kept, however many runs find its row locked");
        }

        await holding.CommitAsync(CancellationToken);
        await RunThumbnailJobAsync(job);

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = ANY($1)", files.ToArray())).Should().Be(8L);
        (await ScalarAsync("SELECT count(*) FROM files.files WHERE id = ANY($1) AND thumbnail_next_at IS NULL", files.ToArray())).Should().Be(4L);
    }

    [Fact]
    public async Task Job_WhenTheProcessEndsOnTheLastAttempt_KeepsTheFileQueuedAndALaterClaimClearsItAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await ExecuteAsync("UPDATE files.files SET thumbnail_attempts = 2, thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
        var gate = new TaskCompletionSource();
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>()) { BeforePut = _ => gate.Task };
        await ParkOtherOrganizationsAsync(org);
        var first = NewThumbnailJob(provider: storage);
        await RunBatchAsync(first);
        await WaitUntilAsync(() => storage.PutsStarted >= 1);
        first.Dispose(); // the process ends before the outcome is applied
        gate.SetResult();

        (await ScalarAsync("SELECT thumbnail_attempts = 3 AND thumbnail_next_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true, "the last attempt does not forget the file");

        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
        var second = new PutHooks(Services.GetRequiredService<IFileStorageProvider>());
        await ParkOtherOrganizationsAsync(org);
        using var restarted = NewThumbnailJob(provider: second);
        await RunThumbnailJobAsync(restarted);

        second.ReadsStarted.Should().Be(0, "its attempts are used up: nothing is tried again");
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    [Fact]
    public async Task Job_WhenTheStoreIsDownForLong_KeepsTheAttemptsAndMakesTheThumbnailsWhenItRecoversAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var provider = new FailingReads(Services.GetRequiredService<IFileStorageProvider>());
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob(provider: provider);

        for (var round = 0; round < 5; round++)
        {
            await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
            await RunThumbnailJobAsync(job);
        }

        provider.Reads.Should().Be(5);
        (await ScalarAsync("SELECT thumbnail_attempts < 3 AND thumbnail_next_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true, "an outage uses no attempts");

        provider.Down = false;
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L);
    }

    [Fact]
    public async Task Expiry_WhileTheObjectsAreBeingWritten_LeavesNoObjectAndSchedulesTheSecondPurgeAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var gate = new TaskCompletionSource();
        var storage = new PutHooks(Services.GetRequiredService<IFileStorageProvider>()) { BeforePut = _ => gate.Task };
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob(provider: storage);
        await RunBatchAsync(job);
        await WaitUntilAsync(() => storage.PutsStarted >= 1);

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = $1", file);
        await RunJobOnceAsync(new FileUploadExpiryJob(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileUploadExpiryJob>.Instance));
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("expired");
        (await ScalarAsync("SELECT final_purge_at > now() + interval '55 minutes' FROM files.files WHERE id = $1", file)).Should().Be(true, "an expired image gets the second purge too");
        gate.SetResult();
        await WaitUntilAsync(() => job.OutcomesReady == 1);
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.PendingWork == 0);

        await AssertThumbnailObjectsAsync(org, file, exist: false);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
    }

    [Fact]
    public async Task Job_ForAWebpWhoseExifComesAfterTheFirst256KiB_MakesOrientedThumbnailsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var plain = TestImages.Photo(4000, 3000, SKEncodedImageFormat.Webp, quality: 90);
        plain.Length.Should().BeGreaterThan(300 * 1024, "the orientation is stored after the first 256 KiB");
        var source = TestImages.WebpWithExifOrientation(plain, 4000, 3000, 6);
        var file = await UploadAsync(org, channel, Alice, source, "image/webp", "rotated.webp");

        await RunThumbnailJobAsync();

        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(2L, "the file is not refused from its first bytes");
        (await ScalarAsync("SELECT height FROM files.thumbnails WHERE file_id = $1 AND width_key = 360", file)).Should().Be(480, "turned a quarter: 3000 x 4000 shown");
    }

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL is the job's own constants with test parameters.")]
    public async Task Queries_OverManyRows_UseTheirIndexesWithoutAnyPlannerSettingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await RunThumbnailJobAsync();
        await using var connection = new NpgsqlConnection(_database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        try
        {
        foreach (var sql in new[]
        {
            // 6,000 more files of the same organization (copies of the first with new ids and keys); 30 of them are due for thumbnails, the rest done, with thumbnail rows.
            $"""
            INSERT INTO files.files
            SELECT (jsonb_populate_record(NULL::files.files, to_jsonb(t) || jsonb_build_object(
                'id', gen_random_uuid(), 'storage_key', t.storage_key || '-' || g, 'thumbnail_next_at', CASE WHEN g <= 30 THEN now() - interval '1 minute' END))).*
            FROM files.files t, generate_series(1, 6000) g WHERE t.id = '{file}'
            """,
            "INSERT INTO files.thumbnails SELECT f.org_id, f.id, w.k, f.storage_key || '.t' || w.k, 64, 48 FROM files.files f, (VALUES (64::smallint), (360::smallint)) w(k) WHERE NOT EXISTS (SELECT 1 FROM files.thumbnails x WHERE x.file_id = f.id)",
            "ANALYZE files.files",
            "ANALYZE files.thumbnails",
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(CancellationToken);
        }

        var claim = await ExplainAsync(connection, "EXPLAIN " + ThumbnailJob.ClaimSql, new object[] { DateTimeOffset.UtcNow, 4, 3, Array.Empty<Guid>() });
        claim.Should().Contain("files_thumbnail_due_idx").And.NotContain("Seq Scan on files");
        var probe = await ExplainAsync(connection, "EXPLAIN " + Backroom.Modules.Files.Infrastructure.FileStore.HasThumbnailsSql, new object[] { org, new[] { file } });
        probe.Should().Contain("thumbnails_pkey").And.NotContain("Seq Scan on thumbnails");
        }
        finally
        {
            // The copies must not stay: other tests share the database, and the due ones would be claimed by their jobs.
            await using var cleanup = new NpgsqlCommand("DELETE FROM files.files WHERE org_id = $1 AND id <> $2", connection);
            cleanup.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
            cleanup.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file });
            await cleanup.ExecuteNonQueryAsync(CancellationToken);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL is the code's own constant with test parameters.")]
    private static async Task<string> ExplainAsync(NpgsqlConnection connection, string sql, object[] parameters)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        var plan = new StringBuilder();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            plan.AppendLine(reader.GetString(0));
        }

        return plan.ToString();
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

    // ---- files.thumbnails-ready.v1: the signal that tells the clients of a message that a thumbnail appeared ----

    [Fact]
    public async Task Job_ForAnAttachedImage_WritesOneIdsOnlyEventWithTheRowsAndNoneForAnUnattachedOrARepeatedOneAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var attached = await UploadAsync(org, channel, Alice, s_photo);
        var unattached = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        await SendOkAsync(org, channel, Alice, "picture", attached);
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();

        await RunThumbnailJobAsync(job);

        var events = await ReadyEventsAsync(org);
        events.Should().ContainSingle().Which.FileId.Should().Be(attached, "an unattached image has no message to tell");
        events[0].OrgId.Should().Be(org);
        var json = System.Text.Json.Nodes.JsonNode.Parse((string)(await ScalarAsync("SELECT convert_from(payload, 'UTF8') FROM files.outbox WHERE org_id = $1 AND event_type = 'files.thumbnails-ready.v1'", org))!)!.AsObject();
        json.Select(pair => pair.Key).Should().BeEquivalentTo(["event_id", "org_id", "occurred_at", "file_id"], "ids only: no name, size, key or width");
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", unattached)).Should().Be(2L);

        // The unattached image is attached later: its rows exist already, the send answer says so, and no event is needed.
        var late = await SendOkAsync(org, channel, Alice, "later", unattached);
        late["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeTrue();
        // A repeat of the work (the same file claimed again) inserts nothing and so tells nobody again.
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", attached);
        await RunThumbnailJobAsync(job);
        (await ReadyEventsAsync(org)).Should().HaveCount(1);
    }

    [Fact]
    public async Task ThumbnailsReadyHandler_AnnouncesTheWholeListWithoutAnEditMarkerToTheMessagesOwnGroupAndRefreshesCopiesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var target = await CreateChannelAsync(org, Alice, "target");
        var first = await UploadAsync(org, channel, Alice, s_photo);
        var second = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        var sent = await SendOkAsync(org, channel, Alice, "two pictures", first, second);
        var messageId = sent["id"]!.GetValue<Guid>();
        using var forwarded = await PostAsync($"/api/v1/orgs/{org}/messages/{messageId}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() });
        forwarded.EnsureSuccessStatusCode();
        var epoch = sent["epoch"]!.GetValue<string>();
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        var events = await ReadyEventsAsync(org);
        events.Select(e => e.FileId).Should().BeEquivalentTo([first, second]);
        var versionBefore = (long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))!;
        var changeBefore = (long)(await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel))!;
        var editedBefore = Live.Edited.Count;

        await RunReadyHandlerAsync(org, events[0]);

        var versionAfter = (long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))!;
        versionAfter.Should().BeGreaterThan(versionBefore);
        (await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel)).Should().Be(changeBefore + 1, "one change number for the one announcement");
        (await ScalarAsync("SELECT edited_at IS NULL FROM messaging.messages WHERE id = $1", messageId)).Should().Be(true, "the edit time does not move and nothing shows as edited");
        var announced = Live.Edited.Skip(editedBefore).ToList();
        var edited = announced.Where(payload => payload.ConversationId == channel).Should().ContainSingle("the message's own group gets one event").Subject;
        edited.MessageId.Should().Be(messageId);
        edited.EditedAt.Should().BeEmpty();
        edited.Text.Should().Be("two pictures");
        edited.Attachments!.Select(file => (file.FileId, file.HasThumbnail)).Should().Equal((first, true), (second, true));
        var changed = await ListAsync(org, channel, Alice, $"?epoch={epoch}&changed_after={changeBefore}");
        changed["items"]!.AsArray().Single()!["attachments"]!.AsArray().Select(file => file!["hasThumbnail"]!.GetValue<bool>()).Should().OnlyContain(value => value, "an offline client finds it with changed_after");
        changed["items"]![0]!["editedAt"].Should().BeNull();
        var copy = (await ListAsync(org, target, Alice))["items"]![0]!;
        copy["attachments"]!.AsArray().Select(file => file!["hasThumbnail"]!.GetValue<bool>()).Should().OnlyContain(value => value, "a forwarded copy follows its original");
        announced.Where(payload => payload.ConversationId != channel).Should().OnlyContain(payload => payload.ConversationId == target && payload.Forward != null, "the only other event is the refresh of the forwarded copy, in the copy's own group, as for a file delete");
    }

    [Fact]
    public async Task ThumbnailsReadyHandler_ForADeletedMessageAFileNoMessageCarriesOrAListWithoutTheThumbnail_DoesNothingAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var sent = await SendOkAsync(org, channel, Alice, "picture", file);
        var messageId = sent["id"]!.GetValue<Guid>();
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        var ready = (await ReadyEventsAsync(org)).Single();
        var plain = await UploadAsync(org, channel, Alice, TestImages.Quadrants(500, 400, SKEncodedImageFormat.Png));
        var noRows = await UploadAsync(org, channel, Alice, TestImages.Quadrants(520, 400, SKEncodedImageFormat.Png));
        await SendOkAsync(org, channel, Alice, "no thumbnail rows yet", noRows);
        await ExecuteAsync("DELETE FROM files.thumbnails WHERE file_id = $1", noRows);
        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{messageId}", Alice, null);
        response.IsSuccessStatusCode.Should().BeTrue();
        var changes = await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel);
        var edited = Live.Edited.Count;

        await RunReadyHandlerAsync(org, ready); // the message was deleted meanwhile
        await RunReadyHandlerAsync(org, new FileThumbnailsReady(Guid.NewGuid(), org, DateTimeOffset.UtcNow, plain)); // no message carries it
        await RunReadyHandlerAsync(org, new FileThumbnailsReady(Guid.NewGuid(), org, DateTimeOffset.UtcNow, Guid.NewGuid())); // unknown
        await RunReadyHandlerAsync(org, new FileThumbnailsReady(Guid.NewGuid(), org, DateTimeOffset.UtcNow, noRows)); // its list does not show a thumbnail

        (await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel)).Should().Be(changes);
        Live.Edited.Count.Should().Be(edited);
    }

    [Fact]
    public async Task Job_ForAMessageThatWasDeletedBeforeTheApply_WritesNoEventAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var sent = await SendOkAsync(org, channel, Alice, "picture", file);
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 1);
        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}", Alice, null);
        response.IsSuccessStatusCode.Should().BeTrue();

        await RunThumbnailJobAsync(job);

        (await ReadyEventsAsync(org)).Should().BeEmpty("the file was released with its message");
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task ThumbnailsReadyHandler_WhenThePlanHidesTheMessage_BumpsTheVersionButSendsNoContentAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        var old = await SendOkAsync(org, channel, Alice, "secret old text", file);
        var messageId = old["id"]!.GetValue<Guid>();
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        var ready = (await ReadyEventsAsync(org)).Single();
        await AgeAsync(messageId);
        await SendOkAsync(org, channel, Alice, "new");
        Limits.Set(org, 14);
        var before = (long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))!;
        var edited = Live.Edited.Count;

        await RunReadyHandlerAsync(org, ready);

        ((long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))!).Should().BeGreaterThan(before, "the change number stays honest");
        Live.Edited.Skip(edited).Should().BeEmpty("a message the plan hides is an unknown message to its readers: no content leaves");
    }

    [Fact]
    public async Task Attach_AfterTheClaimButBeforeTheApply_GetsTheEventAndTheClientEndsWithHasThumbnailTrueAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 1);

        var sent = await SendOkAsync(org, channel, Alice, "picture", file); // the attach commits first: no rows yet
        sent["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeFalse();
        await RunThumbnailJobAsync(job); // the apply commits second and sees an attached file

        var events = await ReadyEventsAsync(org);
        events.Should().ContainSingle().Which.FileId.Should().Be(file);
        await RunReadyHandlerAsync(org, events[0]);
        Live.Edited[^1].Attachments!.Single().HasThumbnail.Should().BeTrue();
        (await ListAsync(org, channel, Alice))["items"]![0]!["attachments"]![0]!["hasThumbnail"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Apply_OfAFileWhoseAttachIsInFlight_IsSkippedAndTheLaterRunWritesTheEventAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await ParkOtherOrganizationsAsync(org);
        using var job = NewThumbnailJob();
        await RunBatchAsync(job);
        await WaitUntilAsync(() => job.OutcomesReady == 1);

        // A transaction that holds the row (as an attach does until it commits) makes the apply skip it; the attach itself then goes through the real path.
        await using var holding = new NpgsqlConnection(_database.SuperuserConnectionString);
        await holding.OpenAsync(CancellationToken);
        await using var hold = await holding.BeginTransactionAsync(CancellationToken);
        await using (var lockRow = new NpgsqlCommand("SELECT id FROM files.files WHERE id = $1 FOR UPDATE", holding, hold))
        {
            lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file });
            await lockRow.ExecuteScalarAsync(CancellationToken);
        }

        await RunBatchAsync(job);
        (await ScalarAsync("SELECT count(*) FROM files.thumbnails WHERE file_id = $1", file)).Should().Be(0L, "the row is held: the apply does not wait");
        await hold.CommitAsync(CancellationToken);
        await SendOkAsync(org, channel, Alice, "picture", file); // the real attach commits while the outcome waits
        await RunThumbnailJobAsync(job);

        (await ReadyEventsAsync(org)).Should().ContainSingle().Which.FileId.Should().Be(file);
    }

    [Fact]
    public async Task Job_ForAMessageWithManyImages_WritesOneEventPerImageAndEachAnnouncementTakesOneChangeNumberAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var files = new List<Guid>();
        for (var index = 0; index < 8; index++)
        {
            files.Add(await UploadAsync(org, channel, Alice, TestImages.Quadrants(600 + (index * 10), 400, SKEncodedImageFormat.Png)));
        }

        await SendOkAsync(org, channel, Alice, "pictures", [.. files]);
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        var events = await ReadyEventsAsync(org);
        var changeBefore = (long)(await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel))!;
        var edited = Live.Edited.Count;

        var clock = Stopwatch.StartNew();
        foreach (var ready in events)
        {
            await RunReadyHandlerAsync(org, ready);
        }

        clock.Stop();
        events.Should().HaveCount(8);
        (await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel)).Should().Be(changeBefore + 8, "one change number per image, as measured: no batching");
        Live.Edited.Count.Should().Be(edited + 8);
        Console.WriteLine($"thumbnails-ready: 8 announcements for one message took {clock.ElapsedMilliseconds} ms ({clock.ElapsedMilliseconds / 8.0:F1} ms each, handler plus its own transaction)");
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task MaintenanceRole_CannotTouchTheFilesOutboxAndTheEnqueueFunctionWritesOnlyForAnAttachedFileWithRowsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var attached = await UploadAsync(org, channel, Alice, s_photo);
        var unattached = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        var withoutRows = await UploadAsync(org, channel, Alice, TestImages.Quadrants(650, 480, SKEncodedImageFormat.Png));
        await SendOkAsync(org, channel, Alice, "picture", attached, withoutRows);
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        await ExecuteAsync("DELETE FROM files.thumbnails WHERE file_id = $1", withoutRows);
        await ExecuteAsync("DELETE FROM files.outbox WHERE org_id = $1 AND event_type = 'files.thumbnails-ready.v1'", org);
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);

        foreach (var privilege in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
        {
            (await RoleScalarAsync<bool>(connection, $"SELECT has_table_privilege('backroom_maintenance', 'files.outbox', '{privilege}') OR (CASE WHEN '{privilege}' = 'DELETE' THEN false ELSE has_any_column_privilege('backroom_maintenance', 'files.outbox', '{privilege}') END)"))
                .Should().BeFalse("outbox " + privilege);
        }

        (await RoleScalarAsync<bool>(connection, "SELECT has_function_privilege('backroom_maintenance', 'files.enqueue_thumbnails_ready(uuid[], uuid[], uuid[], timestamptz)', 'EXECUTE')")).Should().BeTrue();
        (await RoleScalarAsync<long>(connection,
            "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'files' AND p.proname <> 'enqueue_thumbnails_ready' AND has_function_privilege('backroom_maintenance', p.oid, 'EXECUTE')"))
            .Should().Be(0);
        (await RoleScalarAsync<bool>(connection, "SELECT has_function_privilege('public', 'files.enqueue_thumbnails_ready(uuid[], uuid[], uuid[], timestamptz)', 'EXECUTE')")).Should().BeFalse();

        // It writes for an attached file with rows only: not an unattached one, not an attached one without rows, not a file of another organization, not an unknown id.
        (await EnqueueAsync(connection, org, unattached)).Should().Be(0);
        (await EnqueueAsync(connection, org, withoutRows)).Should().Be(0);
        (await EnqueueAsync(connection, Guid.NewGuid(), attached)).Should().Be(0);
        (await EnqueueAsync(connection, org, Guid.NewGuid())).Should().Be(0);
        (await ReadyEventsAsync(org)).Should().BeEmpty();
        (await EnqueueAsync(connection, org, attached)).Should().Be(1);
        (await ReadyEventsAsync(org)).Should().ContainSingle().Which.FileId.Should().Be(attached);

        await using var mismatch = new NpgsqlCommand("SELECT files.enqueue_thumbnails_ready(ARRAY[$1]::uuid[], ARRAY[$2, $2]::uuid[], ARRAY[$3]::uuid[], now())", connection);
        mismatch.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.NewGuid() });
        mismatch.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
        mismatch.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = attached });
        await Assert.ThrowsAsync<PostgresException>(async () => await mismatch.ExecuteScalarAsync(CancellationToken));
    }

    [Fact]
    public async Task Refund_OfAFileThatHasItsThumbnailRowsAlready_IsNotGivenAndTheQueueIsClearedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        var provider = new FailingReads(Services.GetRequiredService<IFileStorageProvider>());
        using var job = NewThumbnailJob(provider: provider);
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file); // claimed again although it is done

        await RunThumbnailJobAsync(job);

        provider.Reads.Should().Be(1);
        (await ScalarAsync("SELECT thumbnail_refunds FROM files.files WHERE id = $1", file)).Should().Be((short)0, "nothing to give back: the thumbnails exist");
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    [Fact]
    public async Task Job_WhenCredentialsClockOrAccessFail_GivesTheAttemptBackButABadRequestOrAMissingObjectUsesItAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        await ParkOtherOrganizationsAsync(org);
        var provider = Services.GetRequiredService<IFileStorageProvider>();
        var outages = new Exception[]
        {
            new Amazon.S3.AmazonS3Exception("denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" },
            new Amazon.S3.AmazonS3Exception("key") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "InvalidAccessKeyId" },
            new Amazon.S3.AmazonS3Exception("signature") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "SignatureDoesNotMatch" },
            new Amazon.S3.AmazonS3Exception("clock") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "RequestTimeTooSkewed" },
            new Amazon.S3.AmazonS3Exception("expired") { StatusCode = HttpStatusCode.BadRequest, ErrorCode = "ExpiredToken" },
            new Amazon.S3.AmazonS3Exception("who") { StatusCode = HttpStatusCode.Unauthorized },
            new Amazon.S3.AmazonS3Exception("slow down") { StatusCode = HttpStatusCode.ServiceUnavailable },
            new UnauthorizedAccessException("no"),
        };
        var charged = new Exception[]
        {
            new Amazon.S3.AmazonS3Exception("bad") { StatusCode = HttpStatusCode.BadRequest, ErrorCode = "InvalidRequest" },
            new Amazon.S3.AmazonS3Exception("range") { StatusCode = HttpStatusCode.RequestedRangeNotSatisfiable },
            new FileNotFoundException("gone"),
        };
        var number = 0;
        foreach (var (failure, refunded) in outages.Select(failure => (failure, true)).Concat(charged.Select(failure => (failure, false))))
        {
            var file = await UploadAsync(org, channel, Alice, TestImages.Quadrants(600 + (number++ * 7), 400, SKEncodedImageFormat.Png));
            await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = NULL WHERE org_id = $1 AND id <> $2 AND thumbnail_next_at IS NOT NULL", org, file);
            using var job = NewThumbnailJob(provider: new FailingReads(provider, failure));
            await RunThumbnailJobAsync(job);

            (await ScalarAsync("SELECT thumbnail_attempts = $2 AND thumbnail_refunds = $3 AND thumbnail_next_at IS NOT NULL FROM files.files WHERE id = $1", file, refunded ? 0 : 1, (short)(refunded ? 1 : 0)))
                .Should().Be(true, failure.GetType().Name + " " + ((failure as Amazon.S3.AmazonS3Exception)?.ErrorCode ?? failure.Message) + (refunded ? " is an outage" : " uses the attempt"));
        }
    }

    [Fact]
    public async Task Job_WhenAWriteIsRefused_FollowsTheSameRuleAsAReadAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var denied = await UploadAsync(org, channel, Alice, s_photo);
        var bad = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        await ParkOtherOrganizationsAsync(org);
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = NULL WHERE id = $1", bad);
        var provider = new PutHooks(Services.GetRequiredService<IFileStorageProvider>())
        {
            Failure = new Amazon.S3.AmazonS3Exception("denied") { StatusCode = HttpStatusCode.Forbidden, ErrorCode = "AccessDenied" },
            FailWhen = _ => true,
        };
        using var job = NewThumbnailJob(provider: provider);
        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT thumbnail_attempts = 0 AND thumbnail_refunds = 1 FROM files.files WHERE id = $1", denied)).Should().Be(true, "access denied on a write is an outage");

        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = NULL WHERE id = $1", denied);
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", bad);
        provider.Failure = new Amazon.S3.AmazonS3Exception("bad") { StatusCode = HttpStatusCode.BadRequest, ErrorCode = "InvalidRequest" };
        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT thumbnail_attempts = 1 AND thumbnail_refunds = 0 FROM files.files WHERE id = $1", bad)).Should().Be(true, "a bad request on a write uses the attempt");
    }

    [Fact]
    public async Task ThumbnailsReadyHandler_OverlappingAFileDelete_NeverSendsAnOlderListUnderANewerVersionAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var kept = await UploadAsync(org, channel, Alice, s_photo);
        var dropped = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        var sent = await SendOkAsync(org, channel, Alice, "two pictures", kept, dropped);
        var messageId = sent["id"]!.GetValue<Guid>();
        await ParkOtherOrganizationsAsync(org);
        await RunThumbnailJobAsync();
        var ready = (await ReadyEventsAsync(org)).Single(e => e.FileId == kept);

        // The ready handler has read the list that it sends (the announcer's own read: the second, after the handler's filter read) and stands still. The delete of the other file is announced meanwhile:
        // with the list read after the conversation's lock, the delete waits for that lock and comes second; with the list read before the lock it would complete now and the old list would go out later.
        _pause.Arm(skip: 1);
        var announcing = RunReadyHandlerAsync(org, ready);
        await _pause.WaitUntilPausedAsync();
        (await DeleteFileAsync(org, dropped, Alice)).Should().Be(HttpStatusCode.NoContent);
        var deleting = RunDeleteHandlerAsync(org, dropped, messageId);
        await Task.WhenAny(deleting, Task.Delay(TimeSpan.FromSeconds(3), CancellationToken));
        _pause.Release();
        await Task.WhenAll(announcing, deleting).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken);

        var latest = Live.Edited.Where(payload => payload.MessageId == messageId).MaxBy(payload => payload.VersionSeq)!;
        latest.Attachments!.Select(file => file.FileId).Should().Equal([kept], "the newest version carries the newest list");
        latest.VersionSeq.Should().Be((long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))!);
        (await ListAsync(org, channel, Alice))["items"]![0]!["attachments"]!.AsArray().Select(file => file!["fileId"]!.GetValue<Guid>()).Should().Equal(kept);
    }

    [Fact]
    public async Task ThumbnailsReadyHandler_OverlappingAnotherReadyEvent_NeverSendsAnOlderListUnderANewerVersionAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var first = await UploadAsync(org, channel, Alice, s_photo);
        var second = await UploadAsync(org, channel, Alice, TestImages.Quadrants(640, 480, SKEncodedImageFormat.Png));
        var sent = await SendOkAsync(org, channel, Alice, "two pictures", first, second);
        var messageId = sent["id"]!.GetValue<Guid>();
        await ParkOtherOrganizationsAsync(org);
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = NULL WHERE id = $1", second);
        await RunThumbnailJobAsync();
        var readyFirst = (await ReadyEventsAsync(org)).Single();

        // The first handler has read the list that it sends (only the first thumbnail exists; the announcer's own read, the second) and stands still. The second thumbnail appears and is announced meanwhile:
        // after the conversation's lock it comes second, with the list read before the lock it would complete now and the older list would go out later.
        _pause.Arm(skip: 1);
        var announcing = RunReadyHandlerAsync(org, readyFirst);
        await _pause.WaitUntilPausedAsync();
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", second);
        await RunThumbnailJobAsync();
        var announcingSecond = RunReadyHandlerAsync(org, (await ReadyEventsAsync(org)).Single(e => e.FileId == second));
        await Task.WhenAny(announcingSecond, Task.Delay(TimeSpan.FromSeconds(3), CancellationToken));
        _pause.Release();
        await Task.WhenAll(announcing, announcingSecond).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken);

        var latest = Live.Edited.Where(payload => payload.MessageId == messageId).MaxBy(payload => payload.VersionSeq)!;
        latest.Attachments!.Select(file => file.HasThumbnail).Should().Equal(true, true);
        latest.VersionSeq.Should().Be((long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))!);
    }

    private async Task RunDeleteHandlerAsync(Guid org, Guid fileId, Guid messageId) =>
        await InOrganizationAsync(org, async services =>
        {
            await services.GetRequiredService<FileDeletedHandler>().HandleAsync(new FileDeleted(Guid.NewGuid(), org, DateTimeOffset.UtcNow, fileId, messageId), CancellationToken);
            await services.GetRequiredService<AfterCommitActions>().RunAsync(CancellationToken);
        });

    private readonly DescribePause _pause = new();

    protected override void ConfigureServicesAfterModules(IServiceCollection services)
    {
        base.ConfigureServicesAfterModules(services);
        var original = services.Last(descriptor => descriptor.ServiceType == typeof(IFileAttachments));
        services.AddSingleton(_pause);
        services.Replace(ServiceDescriptor.Scoped<IFileAttachments>(provider => new PausingFileAttachments(
            original.ImplementationFactory is { } factory ? (IFileAttachments)factory(provider) : (IFileAttachments)ActivatorUtilities.CreateInstance(provider, original.ImplementationType!),
            _pause)));
    }

    /// <summary>Holds one read of file descriptions after <see cref="Arm"/> (the first, or the one after <c>skip</c> others) once it has its answer: a handler that has read its list stands still until <see cref="Release"/>.</summary>
    private sealed class DescribePause
    {
        private TaskCompletionSource? _paused;
        private TaskCompletionSource? _release;

        private int _skip;

        public void Arm(int skip = 0)
        {
            _skip = skip;
            _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task WaitUntilPausedAsync() => (_paused ?? throw new InvalidOperationException("Not armed.")).Task.WaitAsync(TimeSpan.FromSeconds(60));

        public void Release() => _release?.TrySetResult();

        public async Task AfterDescribeAsync()
        {
            if (_paused is null || Interlocked.Decrement(ref _skip) >= 0)
            {
                return;
            }

            var paused = Interlocked.Exchange(ref _paused, null);
            if (paused is null)
            {
                return;
            }

            paused.SetResult();
            await _release!.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
    }

    private sealed class PausingFileAttachments(IFileAttachments inner, DescribePause pause) : IFileAttachments
    {
        public Task<IReadOnlyList<FileAttachment>?> AttachAsync(Guid organizationId, Guid uploaderAccountId, IReadOnlyCollection<Guid> conversationIds, Guid messageId, DateTimeOffset sharedAt, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken) =>
            inner.AttachAsync(organizationId, uploaderAccountId, conversationIds, messageId, sharedAt, fileIds, cancellationToken);

        public async Task<IReadOnlyList<FileAttachment>> DescribeAsync(Guid organizationId, IReadOnlyCollection<Guid> fileIds, CancellationToken cancellationToken)
        {
            var result = await inner.DescribeAsync(organizationId, fileIds, cancellationToken);
            await pause.AfterDescribeAsync();
            return result;
        }

        public Task<int> ReleaseAsync(Guid organizationId, Guid messageId, DateTimeOffset at, CancellationToken cancellationToken) => inner.ReleaseAsync(organizationId, messageId, at, cancellationToken);
    }

    [Fact]
    public async Task Job_WhenTheRefundsAreUsedUp_ChargesTheAttemptsLikeAnyOtherFailureAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, s_photo);
        await ParkOtherOrganizationsAsync(org);
        await ExecuteAsync("UPDATE files.files SET thumbnail_refunds = $2 WHERE id = $1", file, (short)(ThumbnailJob.MaxRefunds - 1));
        var provider = new FailingReads(Services.GetRequiredService<IFileStorageProvider>());
        using var job = NewThumbnailJob(provider: provider);

        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
        await RunThumbnailJobAsync(job);
        (await ScalarAsync("SELECT thumbnail_attempts = 0 AND thumbnail_refunds = $2 FROM files.files WHERE id = $1", file, (short)ThumbnailJob.MaxRefunds)).Should().Be(true, "the last refund is given");

        for (var round = 1; round <= 3; round++)
        {
            await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
            await RunThumbnailJobAsync(job);
            (await ScalarAsync("SELECT thumbnail_attempts FROM files.files WHERE id = $1", file)).Should().Be((short)round, "no refund any more: each failure uses an attempt");
        }

        var reads = provider.Reads;
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = now() - interval '1 second' WHERE id = $1", file);
        await RunThumbnailJobAsync(job);
        provider.Reads.Should().Be(reads, "the attempts are used up: nothing is tried again");
        (await ScalarAsync("SELECT thumbnail_next_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "The SQL comes from the tests; values are parameters.")]
    private static async Task<T> RoleScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private static async Task<int> EnqueueAsync(NpgsqlConnection connection, Guid org, Guid file)
    {
        await using var command = new NpgsqlCommand("SELECT files.enqueue_thumbnails_ready(ARRAY[$1]::uuid[], ARRAY[$2]::uuid[], ARRAY[$3]::uuid[], now())", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = Guid.NewGuid() });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = file });
        return (int)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private async Task<List<FileThumbnailsReady>> ReadyEventsAsync(Guid org)
    {
        await using var connection = new NpgsqlConnection(_database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT payload FROM files.outbox WHERE org_id = $1 AND event_type = 'files.thumbnails-ready.v1' ORDER BY occurred_at, id", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = org });
        var events = new List<FileThumbnailsReady>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            events.Add(IntegrationEventSerializer.Deserialize<FileThumbnailsReady>((byte[])reader[0])!);
        }

        return events;
    }

    private async Task RunReadyHandlerAsync(Guid org, FileThumbnailsReady integrationEvent) =>
        await InOrganizationAsync(org, async services =>
        {
            await services.GetRequiredService<FileThumbnailsReadyHandler>().HandleAsync(integrationEvent, CancellationToken);
            await services.GetRequiredService<AfterCommitActions>().RunAsync(CancellationToken);
        });

    // The database is shared by every test of the run: files that other tests left queued would be claimed first (a batch claims only four). Their rows are parked so a test sees only its own files.
    private async Task ParkOtherOrganizationsAsync(Guid org) =>
        await ExecuteAsync("UPDATE files.files SET thumbnail_next_at = NULL WHERE org_id <> $1 AND thumbnail_next_at IS NOT NULL", org);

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

        public ThumbnailInspection Inspect(ReadOnlyMemory<byte> source, bool partial = false)
        {
            Interlocked.Increment(ref _inspected);
            return inner.Inspect(source, partial);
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
        private int _readsStarted;

        public Func<CancellationToken, Task>? BeforePut { get; set; }

        public Func<string, bool> FailWhen { get; set; } = _ => false;

        /// <summary>What a refused write throws (an I/O error when null).</summary>
        public Exception? Failure { get; set; }

        public int PutsStarted => _putsStarted;

        public int ReadsStarted => _readsStarted;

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
                    throw hooks.Failure ?? new IOException("The store refuses writes.");
                }

                await inner.PutAsync(key, content, contentType, cancellationToken);
            }

            public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) => inner.GetSizeAsync(key, cancellationToken);

            public Task<int> ReadStartAsync(string key, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref hooks._readsStarted);
                return inner.ReadStartAsync(key, buffer, cancellationToken);
            }

            public Task<T> ReadAsync<T>(string key, Func<Stream, Task<T>> consume, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref hooks._readsStarted);
                return inner.ReadAsync(key, consume, cancellationToken);
            }

            public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
        }
    }

    /// <summary>A storage whose reads fail (the store is down), counting the attempts.</summary>
    private sealed class FailingReads(IFileStorageProvider inner, Exception? failure = null) : IFileStorageProvider
    {
        private int _reads;

        public int Reads => _reads;

        /// <summary>false: reads work again (the store recovered).</summary>
        public bool Down { get; set; } = true;

        public IFileStorage ForOrganization(Guid organizationId) => new Storage(inner.ForOrganization(organizationId), this, failure ?? new IOException("The store is down."));

        private sealed class Storage(IFileStorage inner, FailingReads owner, Exception failure) : IFileStorage
        {
            public Task<PresignedUpload> CreateUploadAsync(string key, long size, string contentType, string contentDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateUploadAsync(key, size, contentType, contentDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateDownloadUrlAsync(string key, string contentType, bool overrideDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateDownloadUrlAsync(key, contentType, overrideDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateThumbnailUrlAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken) => inner.CreateThumbnailUrlAsync(key, expiresAt, cancellationToken);

            public Task PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) => inner.PutAsync(key, content, contentType, cancellationToken);

            public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) => inner.GetSizeAsync(key, cancellationToken);

            public Task<int> ReadStartAsync(string key, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                if (!owner.Down)
                {
                    return inner.ReadStartAsync(key, buffer, cancellationToken);
                }

                Interlocked.Increment(ref owner._reads);
                throw failure;
            }

            public Task<T> ReadAsync<T>(string key, Func<Stream, Task<T>> consume, CancellationToken cancellationToken)
            {
                if (!owner.Down)
                {
                    return inner.ReadAsync(key, consume, cancellationToken);
                }

                Interlocked.Increment(ref owner._reads);
                throw failure;
            }

            public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);
        }
    }
}
