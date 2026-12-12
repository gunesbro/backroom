using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Messaging.Application.Attachments;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>Download access, deleting files and messages, and the cleanup jobs (docs/contracts/phase-2.md, flow 6 steps 4 to 6).</summary>
[Collection(CellCollection.Name)]
public sealed class AttachmentLifecycleTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentTestBase(database, keycloak, storage, scanner)
{
    [Fact]
    public async Task Download_OfAFileInAPrivateConversation_IsRefusedForNonMembersAndAllowedForMembersAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret");
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", file);

        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect);
        (await DownloadStatusAsync(org, file, Bob)).Should().Be(HttpStatusCode.NotFound);
        using var refused = await DownloadAsync(org, file, Bob);
        (await ErrorCodeAsync(refused)).Should().Be("files.not_found");
    }

    [Fact]
    public async Task Download_OfAForwardedFile_FollowsTheReadersOfTheCopyAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var secret = await CreatePrivateChannelAsync(org, Alice, "secret");
        var open = await CreateChannelAsync(org, Alice, "open");
        var file = await UploadAsync(org, secret, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, secret, Alice, "x", file);
        await JoinChannelAsync(org, open, Bob);
        (await DownloadStatusAsync(org, file, Bob)).Should().Be(HttpStatusCode.NotFound);

        using var forwarded = await PostAsync($"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}/forward", Alice,
            new { targets = new[] { new { conversationId = open } }, clientRequestId = Guid.NewGuid() });
        forwarded.EnsureSuccessStatusCode();

        (await DownloadStatusAsync(org, file, Bob)).Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task DeleteMessage_ReleasesItsFilesAndTheyCannotBeDownloadedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, channel, Alice, "x", file);

        using var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}", Alice, null);

        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("deleted");
        (await ScalarAsync("SELECT count(*) FROM messaging.message_attachments WHERE file_id = $1", file)).Should().Be(0L);
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task DeleteFile_ByTheUploader_MarksItDeletedAndWritesTheEventAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, channel, Alice, "x", file);

        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("deleted");
        (await ScalarAsync("SELECT count(*) FROM files.outbox WHERE event_type = 'files.file-deleted.v1' AND org_id = $1", org)).Should().Be(1L);
        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await ListAsync(org, channel, Alice))["items"]![0]!["attachments"]!.AsArray().Should().BeEmpty();
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NotFound);
        sent.Should().NotBeNull();
    }

    [Fact]
    public async Task DeleteFile_ByAnotherMember_IsRefusedButAModeratorMayInAPublicChannelAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var channel = await CreateChannelAsync(org, Alice);
        await JoinChannelAsync(org, channel, Bob);
        var bobs = await UploadAsync(org, channel, Bob, TestFiles.Png());
        await SendOkAsync(org, channel, Bob, "x", bobs);
        var alicesFile = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "y", alicesFile);

        (await DeleteFileAsync(org, alicesFile, Bob)).Should().Be(HttpStatusCode.NotFound);
        (await DeleteFileAsync(org, bobs, Alice)).Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task DeleteFile_ByAModeratorInAPrivateChannel_IsRefusedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret", await AccountAsync(Bob));
        var bobs = await UploadAsync(org, channel, Bob, TestFiles.Png());
        await SendOkAsync(org, channel, Bob, "x", bobs);

        (await DeleteFileAsync(org, bobs, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", bobs)).Should().Be("attached");
    }

    [Fact]
    public async Task FileDeletedHandler_RemovesTheFileFromTheMessageBumpsItsVersionAndPublishesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var target = await CreateChannelAsync(org, Alice, "target");
        var keep = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var drop = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, channel, Alice, "x", keep, drop);
        var versionBefore = sent["versionSeq"]!.GetValue<long>();
        using var forwarded = await PostAsync($"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() });
        forwarded.EnsureSuccessStatusCode();
        (await DeleteFileAsync(org, drop, Alice)).Should().Be(HttpStatusCode.NoContent);

        await RunHandlerAsync(org, drop, sent["id"]!.GetValue<Guid>());
        await RunHandlerAsync(org, drop, sent["id"]!.GetValue<Guid>()); // a redelivery changes nothing again

        var page = await ListAsync(org, channel, Alice);
        page["items"]![0]!["attachments"]!.AsArray().Select(a => a!["fileId"]!.GetValue<Guid>()).Should().Equal(keep);
        page["items"]![0]!["versionSeq"]!.GetValue<long>().Should().BeGreaterThan(versionBefore);
        var edited = Live.Edited.Where(e => e.Attachments is not null).ToList();
        edited.Should().Contain(e => e.Attachments!.Count == 1 && e.Attachments[0].FileId == keep);
        (await ScalarAsync("SELECT count(*) FROM messaging.message_attachments WHERE file_id = $1", drop)).Should().Be(0L);
        (await ListAsync(org, target, Alice))["items"]![0]!["attachments"]!.AsArray().Should().HaveCount(1);
    }

    private async Task RunHandlerAsync(Guid org, Guid fileId, Guid messageId) =>
        await InOrganizationAsync(org, async services =>
        {
            await services.GetRequiredService<FileDeletedHandler>().HandleAsync(new FileDeleted(Guid.NewGuid(), org, DateTimeOffset.UtcNow, fileId, messageId), CancellationToken);
            await services.GetRequiredService<Backroom.BuildingBlocks.Application.Messaging.AfterCommitActions>().RunAsync(CancellationToken);
        });

    [Fact]
    public async Task ExpiryJob_ExpiresOldUnattachedUploadsOnlyAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var oldReady = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var freshReady = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var oldAttached = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", oldAttached);
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '25 hours' WHERE id = ANY($1)", new[] { oldReady, oldAttached });

        await RunJobAsync(new FileUploadExpiryJob(TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileUploadExpiryJob>.Instance));

        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", oldReady)).Should().Be("expired");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", freshReady)).Should().Be("ready");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", oldAttached)).Should().Be("attached");
    }

    [Fact]
    public async Task PurgeJob_DeletesTheObjectsOfDeletedAndExpiredFilesAfterTheGraceAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", file);
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        var key = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", file))!;
        var provider = Services.GetRequiredService<IFileStorageProvider>();
        (await provider.ForOrganization(org).GetSizeAsync(key, CancellationToken)).Should().NotBeNull();
        var job = new FileObjectPurgeJob(provider, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<FileObjectPurgeJob>.Instance);

        await RunJobAsync(job); // created a moment ago: a late PUT could still land, so it waits
        (await ScalarAsync("SELECT object_deleted_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);

        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '40 minutes' WHERE id = $1", file);
        await RunJobAsync(job);

        // A completed file that leaves within a day is deleted a second time at final_purge_at (a late PUT through the upload URL could bring the object back).
        (await ScalarAsync("SELECT first_purged_at IS NOT NULL AND object_deleted_at IS NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
        (await provider.ForOrganization(org).GetSizeAsync(key, CancellationToken)).Should().BeNull();
        await ExecuteAsync("UPDATE files.files SET final_purge_at = now() - interval '1 minute' WHERE id = $1", file);
        await RunJobAsync(job);
        (await ScalarAsync("SELECT object_deleted_at IS NOT NULL FROM files.files WHERE id = $1", file)).Should().Be(true);
        await RunJobAsync(job);
        (await ScalarAsync("SELECT count(*) FROM files.files WHERE object_deleted_at IS NOT NULL")).Should().NotBeNull();
    }

    [Fact]
    public async Task MaintenanceRole_CannotReadFileNamesButSeesTheCleanupColumnsAsync()
    {
        await ProvisionForAsync(Alice);
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);

        await using (var allowed = new Npgsql.NpgsqlCommand("SELECT object_deleted_at, deleted_at, status, storage_key FROM files.files LIMIT 1", connection))
        {
            await allowed.ExecuteScalarAsync(CancellationToken);
        }

        await using var denied = new Npgsql.NpgsqlCommand("SELECT name FROM files.files LIMIT 1", connection);
        var failure = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await denied.ExecuteScalarAsync(CancellationToken));
        failure.SqlState.Should().Be("42501");
    }

    private async Task RunJobAsync(IMaintenanceJob job)
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
    }
}
