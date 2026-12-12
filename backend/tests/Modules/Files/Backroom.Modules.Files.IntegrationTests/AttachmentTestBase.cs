using System.Net;
using System.Text.Json.Nodes;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Messaging.Application.Attachments;
using Backroom.Modules.Messaging.Application.Forwarding;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>A cell with attachments, replies, forwarding and private conversations on (docs/contracts/phase-2.md, flow 6 steps 4 to 6).</summary>
public abstract class AttachmentTestBase(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : FilesTestBase(database, keycloak, storage, scanner)
{
    protected override IReadOnlyDictionary<string, string> CellConfiguration => new Dictionary<string, string>
    {
        ["Features:Files"] = "true",
        ["Features:Attachments"] = "true",
        ["Features:Threads"] = "true",
        ["Features:Forwarding"] = "true",
        ["Features:MessageEdit"] = "true",
        ["Features:MessageReply"] = "true",
        ["Features:DirectMessages"] = "true",
    };

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.TryAddScoped<AfterCommitActions>();
        services.AddScoped<ForwardedCopyRefresher>();
        services.AddScoped<AttachmentChangeAnnouncer>();
        services.AddScoped<FileDeletedHandler>();
        services.AddScoped<FileThumbnailsReadyHandler>();
    }

    protected async Task<Guid> CreatePrivateChannelAsync(Guid organizationId, string username, string name, params Guid[] members)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/channels", username, new { name, @private = true, memberAccountIds = members });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }

    protected Task<HttpResponseMessage> SendWithFilesAsync(Guid organizationId, Guid conversationId, string username, string? text, params Guid[] files) =>
        PostAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages", username,
            new { clientMessageId = Guid.NewGuid(), text, attachments = files });

    protected async Task<JsonNode> SendOkAsync(Guid organizationId, Guid conversationId, string username, string? text, params Guid[] files)
    {
        using var response = await SendWithFilesAsync(organizationId, conversationId, username, text, files);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return await ReadJsonAsync(response);
    }

    protected async Task<JsonNode> ListAsync(Guid organizationId, Guid conversationId, string username, string query = "")
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages{query}", username);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    protected async Task<HttpStatusCode> DeleteFileAsync(Guid organizationId, Guid fileId, string username)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/files/{fileId}", username, null);
        return response.StatusCode;
    }

    protected async Task<HttpStatusCode> DownloadStatusAsync(Guid organizationId, Guid fileId, string username)
    {
        using var response = await DownloadAsync(organizationId, fileId, username);
        return response.StatusCode;
    }
}
