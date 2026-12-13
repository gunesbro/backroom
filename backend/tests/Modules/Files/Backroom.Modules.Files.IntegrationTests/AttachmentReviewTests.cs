using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Messaging.Application.Attachments;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>The plan boundary and the membership rules for files, and the hardening of deletion and purge (review of Phase 2 step 22).</summary>
[Collection(CellCollection.Name)]
public sealed class AttachmentReviewTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentPlanTestBase(database, keycloak, storage, scanner)
{
    private const string Privacy = "Privacy";

    [Fact]
    [Trait("Category", Privacy)]
    public async Task FileDeletedHandler_WhenThePlanHidesTheMessage_BumpsTheVersionButSendsNoContentAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var keep = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var drop = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var old = await SendOkAsync(org, channel, Alice, "secret old text", keep, drop);
        await AgeAsync(old["id"]!.GetValue<Guid>());
        await SendOkAsync(org, channel, Alice, "new");
        Limits.Set(org, 14);
        var before = (long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", old["id"]!.GetValue<Guid>()))!;
        (await DeleteFileAsync(org, drop, Alice)).Should().Be(HttpStatusCode.NoContent);

        await RunHandlerAsync(org, drop, old["id"]!.GetValue<Guid>());

        ((long)(await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", old["id"]!.GetValue<Guid>()))!).Should().BeGreaterThan(before);
        Live.Edited.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", Privacy)]
    public async Task Download_WhenThePlanHidesTheMessageOrTheCopy_IsRefusedAndCopiesShowNoFilesAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var source = await CreatePrivateChannelAsync(org, Alice, "source");
        var target = await CreateChannelAsync(org, Alice, "target");
        await JoinChannelAsync(org, target, Bob);
        var hiddenOriginalFile = await UploadAsync(org, source, Alice, TestFiles.Png());
        var hiddenOriginal = await SendOkAsync(org, source, Alice, "old", hiddenOriginalFile);
        var visibleOriginalFile = await UploadAsync(org, source, Alice, TestFiles.Png());
        var visibleOriginal = await SendOkAsync(org, source, Alice, "new", visibleOriginalFile);
        var hiddenCopy = await ForwardAsync(org, visibleOriginal["id"]!.GetValue<Guid>(), target);
        var copyOfHidden = await ForwardAsync(org, hiddenOriginal["id"]!.GetValue<Guid>(), target);
        await SendOkAsync(org, source, Alice, "newest");
        await SendOkAsync(org, target, Alice, "newest");
        await AgeAsync(hiddenOriginal["id"]!.GetValue<Guid>());
        await AgeAsync(hiddenCopy);
        Limits.Set(org, 14);

        // The original is hidden: neither its own conversation nor a visible copy opens the file.
        (await DownloadStatusAsync(org, hiddenOriginalFile, Alice)).Should().Be(HttpStatusCode.NotFound);
        (await DownloadStatusAsync(org, hiddenOriginalFile, Bob)).Should().Be(HttpStatusCode.NotFound);
        var page = await ListAsync(org, target, Bob);
        var copy = page["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == copyOfHidden)!;
        copy["forward"]!["hidden"]!.GetValue<bool>().Should().BeTrue();
        copy["attachments"]!.AsArray().Should().BeEmpty();
        // The copy is hidden, the original is not: a person who reads only the copy's conversation gets nothing, the original's readers still do.
        (await DownloadStatusAsync(org, visibleOriginalFile, Bob)).Should().Be(HttpStatusCode.NotFound);
        (await DownloadStatusAsync(org, visibleOriginalFile, Alice)).Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    [Trait("Category", Privacy)]
    public async Task Download_AfterTheMemberLeavesOrIsRemoved_IsRefusedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var bob = await AccountAsync(Bob);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret", bob);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", file);
        (await DownloadStatusAsync(org, file, Bob)).Should().Be(HttpStatusCode.Redirect);

        using var left = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/leave", Bob, null);
        left.EnsureSuccessStatusCode();
        (await DownloadStatusAsync(org, file, Bob)).Should().Be(HttpStatusCode.NotFound);

        var other = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "y", other);
        using var added = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/members", Alice, new { accountIds = new[] { bob } });
        added.EnsureSuccessStatusCode();
        (await DownloadStatusAsync(org, other, Bob)).Should().Be(HttpStatusCode.Redirect);
        await ExecuteAsync("UPDATE messaging.conversation_members SET left_at = now() WHERE conversation_id = $1 AND account_id = $2", channel, bob); // as a removal does
        (await DownloadStatusAsync(org, other, Bob)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    [Trait("Category", Privacy)]
    public async Task Download_OfAThreadReplyFile_IsRefusedForANonMemberOfAPrivateParentAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var channel = await CreatePrivateChannelAsync(org, Alice, "secret");
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "re", attachments = new[] { file } });
        reply.EnsureSuccessStatusCode();

        (await DownloadStatusAsync(org, file, Alice)).Should().Be(HttpStatusCode.Redirect);
        (await DownloadStatusAsync(org, file, Bob)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task FileDeletedHandler_OnRedelivery_LeavesTheVersionAloneAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, channel, Alice, "x", file);
        var id = sent["id"]!.GetValue<Guid>();
        (await DeleteFileAsync(org, file, Alice)).Should().Be(HttpStatusCode.NoContent);
        await RunHandlerAsync(org, file, id);
        var once = await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", id);
        var changes = await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel);

        await RunHandlerAsync(org, file, id);

        (await ScalarAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", id)).Should().Be(once);
        (await ScalarAsync("SELECT change_seq FROM messaging.conversations WHERE id = $1", channel)).Should().Be(changes);
        Live.Edited.Count(e => e.Attachments is not null).Should().Be(1);
    }

    [Fact]
    public async Task Send_WithFilesOnAnEmptyAttachmentList_PostsLiveEmptyAttachmentsAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        await SendOkAsync(org, channel, Alice, "plain");

        Live.Posted.Single().Message.Attachments.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task MarkDeleted_OfAFileAttachedAfterTheCallerReadIt_ReportsTheMessageAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var stale = (await InFilesAsync(org, store => store.FindAsync(org, file, CancellationToken)))!; // read while still ready
        var sent = await SendOkAsync(org, channel, Alice, "x", file); // attached after that read
        stale.MessageId.Should().BeNull();

        var marked = await InFilesAsync(org, store => store.MarkDeletedAsync(org, file, DateTimeOffset.UtcNow, CancellationToken));

        marked.Should().Be(new MarkedDeleted(true, sent["id"]!.GetValue<Guid>()));
    }

    [Fact]
    public async Task PurgeJob_WhenOneObjectCannotBeDeleted_RemovesTheOthersAndDelaysTheFailingOneAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var bad = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var good = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "x", bad, good);
        (await DeleteFileAsync(org, bad, Alice)).Should().Be(HttpStatusCode.NoContent);
        (await DeleteFileAsync(org, good, Alice)).Should().Be(HttpStatusCode.NoContent);
        await ExecuteAsync("UPDATE files.files SET created_at = now() - interval '2 hours' WHERE id = ANY($1)", new[] { bad, good });
        var badKey = (string)(await ScalarAsync("SELECT storage_key FROM files.files WHERE id = $1", bad))!;
        var provider = new FailingProvider(Services.GetRequiredService<IFileStorageProvider>(), badKey);
        var job = new FileObjectPurgeJob(provider, TimeProvider.System, NullLogger<FileObjectPurgeJob>.Instance);

        await RunJobAsync(job);

        (await ScalarAsync("SELECT first_purged_at IS NOT NULL FROM files.files WHERE id = $1", good)).Should().Be(true, "its first delete is recorded; the second is due after 24 hours");
        (await ScalarAsync("SELECT first_purged_at IS NULL AND object_deleted_at IS NULL FROM files.files WHERE id = $1", bad)).Should().Be(true);
        (await ScalarAsync("SELECT purge_attempts FROM files.files WHERE id = $1", bad)).Should().Be((short)1);
        (await ScalarAsync("SELECT purge_next_at > now() FROM files.files WHERE id = $1", bad)).Should().Be(true);
        var calls = provider.Calls;
        await RunJobAsync(job); // delayed: not tried again at once
        provider.Calls.Should().Be(calls);
    }

    private async Task RunHandlerAsync(Guid org, Guid fileId, Guid messageId) =>
        await InOrganizationAsync(org, async services =>
        {
            await services.GetRequiredService<FileDeletedHandler>().HandleAsync(new FileDeleted(Guid.NewGuid(), org, DateTimeOffset.UtcNow, fileId, messageId), CancellationToken);
            await services.GetRequiredService<Backroom.BuildingBlocks.Application.Messaging.AfterCommitActions>().RunAsync(CancellationToken);
        });

    private async Task<T> InFilesAsync<T>(Guid org, Func<IFileStore, Task<T>> work)
    {
        T result = default!;
        await InOrganizationAsync(org, async services => result = await work(services.GetRequiredService<IFileStore>()));
        return result;
    }

    private async Task<Guid> ForwardAsync(Guid org, Guid messageId, Guid target)
    {
        using var response = await PostAsync($"/api/v1/orgs/{org}/messages/{messageId}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["copies"]![0]!["messageId"]!.GetValue<Guid>();
    }

    private async Task RunJobAsync(FileObjectPurgeJob job)
    {
        await using var connection = NewMaintenanceConnection();
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
    }

    private sealed class FailingProvider(IFileStorageProvider inner, string failingKey) : IFileStorageProvider
    {
        private int _calls;

        public int Calls => _calls;

        public IFileStorage ForOrganization(Guid organizationId) => new Failing(inner.ForOrganization(organizationId), failingKey, () => Interlocked.Increment(ref _calls));

        private sealed class Failing(IFileStorage inner, string failingKey, Action count) : IFileStorage
        {
            public Task<PresignedUpload> CreateUploadAsync(string key, long size, string contentType, string contentDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateUploadAsync(key, size, contentType, contentDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateDownloadUrlAsync(string key, string contentType, bool overrideDisposition, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
                inner.CreateDownloadUrlAsync(key, contentType, overrideDisposition, expiresAt, cancellationToken);

            public Task<Uri> CreateThumbnailUrlAsync(string key, DateTimeOffset expiresAt, CancellationToken cancellationToken) => inner.CreateThumbnailUrlAsync(key, expiresAt, cancellationToken);

            public Task PutAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken cancellationToken) => inner.PutAsync(key, content, contentType, cancellationToken);

            public Task<long?> GetSizeAsync(string key, CancellationToken cancellationToken) => inner.GetSizeAsync(key, cancellationToken);

            public Task<int> ReadStartAsync(string key, Memory<byte> buffer, CancellationToken cancellationToken) => inner.ReadStartAsync(key, buffer, cancellationToken);

            public Task<T> ReadAsync<T>(string key, Func<Stream, Task<T>> consume, CancellationToken cancellationToken) => inner.ReadAsync(key, consume, cancellationToken);

            public Task DeleteAsync(string key, CancellationToken cancellationToken)
            {
                if (key == failingKey)
                {
                    count();
                    throw new InvalidOperationException("The store is down for this object.");
                }

                return inner.DeleteAsync(key, cancellationToken);
            }
        }
    }
}
