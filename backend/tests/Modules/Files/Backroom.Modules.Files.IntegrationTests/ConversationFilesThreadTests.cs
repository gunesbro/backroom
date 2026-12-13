using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>
/// The files of thread replies in the Files tab (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): the thread composer uploads to the parent conversation, so a
/// reply's file is listed in the parent's tab with the reply's <c>messageId</c>, and the item carries <c>threadId</c> and <c>rootMessageId</c> so a client can open the reply
/// (a message of a thread is not inside the parent's own history). The two are absent for a message of the asked conversation itself.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ConversationFilesThreadTests(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : ConversationFilesTestBase(database, keycloak, storage, scanner)
{
    private async Task<(Guid FileId, Guid MessageId, Guid ThreadId)> ReplyWithFileAsync(Guid organizationId, Guid conversationId, Guid rootId, string username, string text = "re")
    {
        var file = await UploadAsync(organizationId, conversationId, username, TestFiles.Png());
        using var reply = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages/{rootId}/replies", username,
            new { clientMessageId = Guid.NewGuid(), text, attachments = new[] { file } });
        reply.StatusCode.Should().Be(HttpStatusCode.Created, await reply.Content.ReadAsStringAsync(CancellationToken));
        var body = await ReadJsonAsync(reply);
        return (file, body["message"]!["id"]!.GetValue<Guid>(), body["threadId"]!.GetValue<Guid>());
    }

    [Fact]
    public async Task List_ForAReplysFileInAChannel_NamesTheThreadAndItsRootAndOnlyThereAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var (replyFile, replyMessage, threadId) = await ReplyWithFileAsync(org, channel, root, Alice);
        var (plainFile, plainMessage) = await ShareAsync(org, channel, Alice);

        var items = (await FilesPageAsync(org, channel, Alice))["items"]!.AsArray();

        FileIds(await FilesPageAsync(org, channel, Alice)).Should().Equal(plainFile, replyFile);
        items[0]!.AsObject().Select(pair => pair.Key).Should().BeEquivalentTo("fileId", "name", "size", "kind", "hasThumbnail", "sharedBy", "messageId", "createdAt");
        items[0]!["messageId"]!.GetValue<Guid>().Should().Be(plainMessage);
        items[1]!["messageId"]!.GetValue<Guid>().Should().Be(replyMessage, "the reply is the message that carries the file");
        items[1]!["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        items[1]!["rootMessageId"]!.GetValue<Guid>().Should().Be(root);
    }

    [Fact]
    public async Task List_ForAReplysFileInADirectConversation_NamesTheThreadAndItsRootAsync()
    {
        var org = await ProvisionForAsync(Alice);
        await AddMemberAsync(org, Bob, SystemRoles.Member);
        var bob = await AccountAsync(Bob);
        using var opened = await PostAsync($"/api/v1/orgs/{org}/dms", Alice, new { accountIds = new[] { bob } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created);
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var root = (await SendOkAsync(org, dm, Alice, "root"))["id"]!.GetValue<Guid>();
        var (replyFile, replyMessage, threadId) = await ReplyWithFileAsync(org, dm, root, Bob);

        foreach (var reader in new[] { Alice, Bob })
        {
            var item = (await FilesPageAsync(org, dm, reader))["items"]!.AsArray().Single()!;
            item["fileId"]!.GetValue<Guid>().Should().Be(replyFile);
            item["messageId"]!.GetValue<Guid>().Should().Be(replyMessage);
            item["threadId"]!.GetValue<Guid>().Should().Be(threadId);
            item["rootMessageId"]!.GetValue<Guid>().Should().Be(root);
        }
    }

    [Fact]
    public async Task List_WhenTheRootWasDeleted_StillListsTheReplysFileWithTheThreadAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var (replyFile, replyMessage, threadId) = await ReplyWithFileAsync(org, channel, root, Alice);
        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{root}", Alice, null))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var item = (await FilesPageAsync(org, channel, Alice))["items"]!.AsArray().Single()!;

        item["fileId"]!.GetValue<Guid>().Should().Be(replyFile, "a deleted root keeps its thread under a tombstone, and the reply stays readable");
        item["messageId"]!.GetValue<Guid>().Should().Be(replyMessage);
        item["threadId"]!.GetValue<Guid>().Should().Be(threadId);
        item["rootMessageId"]!.GetValue<Guid>().Should().Be(root);
    }

    [Fact]
    public async Task List_WhenTheReplyIsDeleted_LeavesItsFileAndThreadOutAsync()
    {
        var org = await ProvisionForAsync(Alice);
        var channel = await CreateChannelAsync(org, Alice);
        var root = (await SendOkAsync(org, channel, Alice, "root"))["id"]!.GetValue<Guid>();
        var (_, replyMessage, threadId) = await ReplyWithFileAsync(org, channel, root, Alice);
        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{org}/messages/{replyMessage}", Alice, null))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var page = await FilesPageAsync(org, channel, Alice);

        FileIds(page).Should().BeEmpty();
        page.ToJsonString().Should().NotContain(threadId.ToString());
    }
}
