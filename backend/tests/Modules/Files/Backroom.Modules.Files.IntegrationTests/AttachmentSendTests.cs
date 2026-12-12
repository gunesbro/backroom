using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>Sending messages with files and reading them back (docs/contracts/phase-2.md, flow 6 step 4).</summary>
[Collection(CellCollection.Name)]
public sealed class AttachmentSendTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentTestBase(database, keycloak, storage, scanner)
{
    [Fact]
    public async Task Send_WithReadyFiles_AttachesThemInOrderAndReadsCarryThemAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var first = await UploadAsync(org, channel, Alice, TestFiles.Png(), name: "a.png");
        var second = await UploadAsync(org, channel, Alice, TestFiles.Png(), name: "b.png");

        var sent = await SendOkAsync(org, channel, Alice, "look", second, first);

        sent["attachments"]!.AsArray().Select(a => a!["fileId"]!.GetValue<Guid>()).Should().Equal(second, first);
        sent["attachments"]![0]!["name"]!.GetValue<string>().Should().Be("b.png");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", first)).Should().Be("attached");
        var page = await ListAsync(org, channel, Alice);
        page["items"]![0]!["attachments"]!.AsArray().Should().HaveCount(2);
        var around = await ListAsync(org, channel, Alice, $"?epoch={sent["epoch"]!.GetValue<string>()}&around={sent["id"]!.GetValue<Guid>()}");
        around["items"]!.AsArray().Single()!["attachments"]!.AsArray().Should().HaveCount(2);
        var changed = await ListAsync(org, channel, Alice, $"?epoch={sent["epoch"]!.GetValue<string>()}&changed_after=0");
        changed["items"]!.AsArray().Single()!["attachments"]!.AsArray().Should().HaveCount(2);
        Live.Posted.Single().Message.Attachments!.Select(a => a.FileId).Should().Equal(second, first);
    }

    [Fact]
    public async Task Send_WithFilesOnly_IsAllowedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        var sent = await SendOkAsync(org, channel, Alice, null, file);

        sent["text"]!.GetValue<string>().Should().BeEmpty();
        sent["attachments"]!.AsArray().Should().HaveCount(1);
    }

    [Fact]
    public async Task Send_WithNoTextAndNoFiles_IsRefusedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        using var response = await SendWithFilesAsync(org, channel, Alice, null);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Send_WithMoreThanTenFiles_IsRefusedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        using var response = await SendWithFilesAsync(org, channel, Alice, "x", [.. Enumerable.Range(0, 11).Select(_ => Guid.NewGuid())]);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(response)).Should().Be("messaging.attachment_invalid");
    }

    [Fact]
    public async Task Send_WithADuplicateOrUnknownFile_IsRefusedAndNothingIsPostedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        using var duplicate = await SendWithFilesAsync(org, channel, Alice, "x", file, file);
        using var unknown = await SendWithFilesAsync(org, channel, Alice, "x", file, Guid.NewGuid());

        duplicate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        unknown.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(unknown)).Should().Be("messaging.attachment_invalid");
        (await ScalarAsync("SELECT count(*) FROM messaging.messages WHERE conversation_id = $1", channel)).Should().Be(0L);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("ready");
    }

    [Fact]
    public async Task Send_WithAnotherPersonsFileOrAnotherConversationsFile_IsRefusedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var other = await CreateChannelAsync(org, Alice, "other");
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        await JoinChannelAsync(org, channel, Bob);
        var bobs = await UploadAsync(org, channel, Bob, TestFiles.Png());
        var elsewhere = await UploadAsync(org, other, Alice, TestFiles.Png());

        using var theirs = await SendWithFilesAsync(org, channel, Alice, "x", bobs);
        using var wrongConversation = await SendWithFilesAsync(org, channel, Alice, "x", elsewhere);

        (await ErrorCodeAsync(theirs)).Should().Be("messaging.attachment_invalid");
        (await ErrorCodeAsync(wrongConversation)).Should().Be("messaging.attachment_invalid");
    }

    [Fact]
    public async Task Send_WithAFileThatIsNotReadyOrAlreadyAttached_IsRefusedAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var pending = await StartAsync(org, channel, Alice, "p.png", 10, "image/png");
        var used = await UploadAsync(org, channel, Alice, TestFiles.Png());
        await SendOkAsync(org, channel, Alice, "first", used);

        using var notReady = await SendWithFilesAsync(org, channel, Alice, "x", pending.FileId);
        using var again = await SendWithFilesAsync(org, channel, Alice, "x", used);

        (await ErrorCodeAsync(notReady)).Should().Be("messaging.attachment_invalid");
        (await ErrorCodeAsync(again)).Should().Be("messaging.attachment_invalid");
    }

    [Fact]
    public async Task Send_RepeatedWithTheSameClientId_AttachesOnceAndAnswersTheSameAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var body = new { clientMessageId = Guid.NewGuid(), text = "once", attachments = new[] { file } };

        using var first = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages", Alice, body);
        using var second = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages", Alice, body);

        first.StatusCode.Should().Be(HttpStatusCode.Created);
        second.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(second))["attachments"]!.AsArray().Should().HaveCount(1);
        (await ScalarAsync("SELECT count(*) FROM messaging.message_attachments WHERE org_id = $1", org)).Should().Be(1L);
    }

    [Fact]
    public async Task Reply_WithAFileOfTheThreadOrItsChannel_CarriesItAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());

        using var reply = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages/{root}/replies", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "re", attachments = new[] { file } });

        reply.StatusCode.Should().Be(HttpStatusCode.Created);
        (await ReadJsonAsync(reply))["message"]!["attachments"]!.AsArray().Should().HaveCount(1);
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", file)).Should().Be("attached");
    }

    [Fact]
    public async Task Forward_OfAMessageWithFiles_ShowsTheOriginalsFilesInTheCopyAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var target = await CreateChannelAsync(org, Alice, "target");
        var file = await UploadAsync(org, channel, Alice, TestFiles.Png());
        var sent = await SendOkAsync(org, channel, Alice, "pic", file);

        using var forwarded = await PostAsync($"/api/v1/orgs/{org}/messages/{sent["id"]!.GetValue<Guid>()}/forward", Alice,
            new { targets = new[] { new { conversationId = target } }, clientRequestId = Guid.NewGuid() });
        forwarded.EnsureSuccessStatusCode();

        var page = await ListAsync(org, target, Alice);
        page["items"]![0]!["attachments"]!.AsArray().Single()!["fileId"]!.GetValue<Guid>().Should().Be(file);
    }

    [Fact]
    public async Task Send_WithAnotherOrganizationsFile_IsRefusedAsync()
    {
        var orgA = await ProvisionForAsync(Alice);
        var channelA = await CreateChannelAsync(orgA, Alice);
        var fileA = await UploadAsync(orgA, channelA, Alice, TestFiles.Png());
        var orgB = await ProvisionForAsync(Bob);
        var channelB = await CreateChannelAsync(orgB, Bob);

        using var response = await SendWithFilesAsync(orgB, channelB, Bob, "x", fileA);

        (await ErrorCodeAsync(response)).Should().Be("messaging.attachment_invalid");
        (await ScalarAsync("SELECT status FROM files.files WHERE id = $1", fileA)).Should().Be("ready");
    }
}

/// <summary>With <c>Features:Attachments</c> off, a send naming files is refused and reads carry no field.</summary>
[Collection(CellCollection.Name)]
public sealed class AttachmentFlagOffTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : FilesTestBase(database, keycloak, storage, scanner)
{
    [Fact]
    public async Task Send_WithAttachmentsFlagOff_IsRefusedAndReadsHaveNoFieldAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);

        using var response = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages", Alice,
            new { clientMessageId = Guid.NewGuid(), text = "x", attachments = new[] { Guid.NewGuid() } });
        using var plain = await PostAsync($"/api/v1/orgs/{org}/conversations/{channel}/messages", Alice, new { clientMessageId = Guid.NewGuid(), text = "plain" });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorCodeAsync(response)).Should().Be("messaging.attachments_unavailable");
        (await ReadJsonAsync(plain)).AsObject().ContainsKey("attachments").Should().BeFalse();
    }
}
