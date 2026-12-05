using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:SavedItems</c> and the activity feed on (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"), with the
/// helpers the saved tests share.
/// </summary>
public abstract class SavedTestBase(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    protected override bool SavedItemsEnabled => true;

    protected sealed record SavedRow(DateTimeOffset? RemindAt, DateTimeOffset? RemindedAt);

    protected Task<HttpResponseMessage> PutSavedAsync(Guid organizationId, Guid messageId, string username, object? body = null) =>
        SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/saved/{messageId}", username, body);

    protected Task<HttpResponseMessage> DeleteSavedAsync(Guid organizationId, Guid messageId, string username) =>
        SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/saved/{messageId}", username, null);

    protected Task<HttpResponseMessage> ListSavedAsync(Guid organizationId, string username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/saved{query}", username);

    protected async Task SaveAsync(Guid organizationId, Guid messageId, string username, object? body = null)
    {
        using var response = await PutSavedAsync(organizationId, messageId, username, body);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    protected async Task<JsonNode> SavedPageAsync(Guid organizationId, string username, string query = "")
    {
        using var response = await ListSavedAsync(organizationId, username, query);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    protected async Task<Guid[]> SavedIdsAsync(Guid organizationId, string username, string query = "") =>
        [.. (await SavedPageAsync(organizationId, username, query))["items"]!.AsArray().Select(item => item!["message"]!["id"]!.GetValue<Guid>())];

    protected static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    protected static string In(TimeSpan span) => Iso(DateTimeOffset.UtcNow + span);

    protected async Task<JsonNode> MessageInListAsync(Guid organizationId, Guid conversationId, Guid messageId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages?limit=100", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadJsonAsync(response))["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == messageId)!;
    }

    protected async Task<Guid> SendIdAsync(Guid organizationId, Guid conversationId, string username, string text) =>
        (await SendMessageAsync(organizationId, conversationId, username, text))["id"]!.GetValue<Guid>();

    /// <summary>The saved row as the database holds it: the reminder time and the time the job claimed it.</summary>
    protected async Task<SavedRow?> RowAsync(Guid organizationId, Guid accountId, Guid messageId)
    {
        if (await SavedCountAsync(organizationId, accountId, messageId) == 0)
        {
            return null;
        }

        var row = await QuerySingleAsync(
            "SELECT remind_at, reminded_at FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2 AND message_id = $3", organizationId, accountId, messageId);
        return new SavedRow(AsTime(row[0]), AsTime(row[1]));
    }

    private async Task<long> SavedCountAsync(Guid organizationId, Guid accountId, Guid messageId) =>
        (long)(await QuerySingleAsync(
            "SELECT count(*) FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2 AND message_id = $3", organizationId, accountId, messageId))[0]!;

    // Npgsql hands a timestamptz to GetValues as a UTC DateTime.
    private static DateTimeOffset? AsTime(object? value) => value is DateTime time ? new DateTimeOffset(time, TimeSpan.Zero) : null;

    protected async Task<long> SavedCountAsync(Guid organizationId, Guid accountId) =>
        (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.saved_items WHERE org_id = $1 AND account_id = $2", organizationId, accountId))[0]!;
}
