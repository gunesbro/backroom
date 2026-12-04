using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:SidebarPrefs</c>, <c>Features:ReadState</c>, <c>Features:DirectMessages</c> and the activity feed on (docs/contracts/phase-2.md,
/// "Server details (step 17)"), with the helpers the sidebar tests share.
/// </summary>
public abstract class SidebarTestBase(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    protected override bool SidebarPrefsEnabled => true;

    protected Task<HttpResponseMessage> PutPrefsAsync(Guid organizationId, Guid conversationId, string username, object body) =>
        SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/prefs", username, body);

    protected async Task<JsonNode> PrefsAsync(Guid organizationId, Guid conversationId, string username, object body)
    {
        using var response = await PutPrefsAsync(organizationId, conversationId, username, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    protected Task<HttpResponseMessage> ListAsync(Guid organizationId, string username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/conversations{query}", username);

    protected async Task<Guid[]> ListIdsAsync(Guid organizationId, string username, string query = "")
    {
        using var response = await ListAsync(organizationId, username, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await ReadJsonAsync(response))["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>())];
    }

    protected async Task<Guid> OpenDmAsync(Guid organizationId, string username, params Guid[] accountIds)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", username, new { accountIds });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }

    protected Task<HttpResponseMessage> SectionsAsync(Guid organizationId, string username) =>
        GetAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", username);

    protected async Task<JsonNode> CreateSectionAsync(Guid organizationId, string username, string name, double? position = null)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", username, new { name, position });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadJsonAsync(response);
    }

    protected Task<HttpResponseMessage> PatchSectionAsync(Guid organizationId, string sectionId, string username, object body) =>
        SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/sidebar/sections/{sectionId}", username, body);

    protected Task<HttpResponseMessage> DeleteSectionAsync(Guid organizationId, string sectionId, string username) =>
        SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/sidebar/sections/{sectionId}", username, null);

    protected async Task<string[]> SectionIdsAsync(Guid organizationId, string username)
    {
        using var response = await SectionsAsync(organizationId, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await ReadJsonAsync(response))["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>())];
    }

    protected Task SetNameAsync(Guid organizationId, Guid account, string displayName) =>
        ExecuteAsync("UPDATE organization.members SET display_name = $3 WHERE org_id = $1 AND account_id = $2", organizationId, account, displayName);

    /// <summary>A silent member with a display name.</summary>
    protected async Task<Guid> AddNamedMemberAsync(Guid organizationId, string displayName)
    {
        var account = await AddSilentMemberAsync(organizationId);
        await SetNameAsync(organizationId, account, displayName);
        return account;
    }
}
