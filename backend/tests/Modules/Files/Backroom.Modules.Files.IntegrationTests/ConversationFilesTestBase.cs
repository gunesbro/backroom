using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>An attachments cell with the plan limits on and the helpers of the Files tab tests (docs/contracts/phase-2.md, "Server details (step 25, tabs)").</summary>
public abstract class ConversationFilesTestBase(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentPlanTestBase(database, keycloak, storage, scanner)
{
    protected const string Privacy = "Privacy";

    protected Task<HttpResponseMessage> FilesTabAsync(Guid organizationId, Guid conversationId, string? username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/files{query}", username);

    protected async Task<JsonNode> FilesPageAsync(Guid organizationId, Guid conversationId, string username, string query = "")
    {
        using var response = await FilesTabAsync(organizationId, conversationId, username, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
        return await ReadJsonAsync(response);
    }

    protected static Guid[] FileIds(JsonNode page) => [.. page["items"]!.AsArray().Select(item => item!["fileId"]!.GetValue<Guid>())];

    /// <summary>Uploads a file and sends it in a message of its own; returns the file and the message.</summary>
    protected async Task<(Guid FileId, Guid MessageId)> ShareAsync(
        Guid organizationId, Guid conversationId, string username, byte[]? content = null, string contentType = "image/png", string name = "photo.png")
    {
        var file = await UploadAsync(organizationId, conversationId, username, content ?? TestFiles.Png(), contentType, name);
        var sent = await SendOkAsync(organizationId, conversationId, username, "shared", file);
        return (file, sent["id"]!.GetValue<Guid>());
    }

    protected async Task AddBobAsync(Guid organizationId, Guid? channelId = null)
    {
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        if (channelId is { } channel)
        {
            await JoinChannelAsync(organizationId, channel, Bob);
        }
    }

    /// <summary>Gives the files one creation and sharing time (the sharing time is the carrying message's: the tab lists by it).</summary>
    protected Task SetFileTimeAsync(DateTimeOffset at, params Guid[] fileIds) =>
        ExecuteAsync("UPDATE files.files SET created_at = $2, shared_at = $2 WHERE id = ANY($1)", fileIds, at);
}
