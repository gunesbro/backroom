using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Backroom.Modules.Messaging.Application.Scheduled;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Modules.Presence.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:ScheduledMessages</c> on and a fake clock (docs/contracts/phase-2.md, "Server details (step 18)"), with the helpers the scheduled-message
/// tests share. The dispatch job runs as the real maintenance role against the fake clock; its events are delivered to the consumer the way the host does.
/// </summary>
public abstract class ScheduledTestBase(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    protected FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    /// <summary>The given UTC time of day tomorrow: the fake clock starts at the real time and cannot go back, so tests never set a fixed date.</summary>
    protected DateTimeOffset TomorrowAt(int hour, int minute = 0) =>
        new DateTimeOffset(Time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero).AddDays(1).AddHours(hour).AddMinutes(minute);

    internal FakeAccountTimeZones Zones { get; } = new();

    protected override TimeProvider? Clock => Time;

    protected override bool ScheduledMessagesEnabled => true;

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        // The database is shared by the tests of the collection: the dispatch job counts every organization's rows, so each test starts with none.
        await ExecuteAsync("DELETE FROM messaging.scheduled_messages");
    }

    protected override void ConfigureCellServices(IServiceCollection services)
    {
        base.ConfigureCellServices(services);
        services.AddSingleton<IAccountTimeZones>(Zones);
    }

    protected string At(TimeSpan lead) => (Time.GetUtcNow() + lead).ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    protected async Task<Guid> DmAsync(Guid organizationId, string username, params Guid[] accountIds)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", username, new { accountIds });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }

    protected async Task<Guid> AddNamedMemberAsync(Guid organizationId, string displayName)
    {
        var account = await AddSilentMemberAsync(organizationId);
        await ExecuteAsync("UPDATE organization.members SET display_name = $3 WHERE org_id = $1 AND account_id = $2", organizationId, account, displayName);
        return account;
    }

    protected Task<HttpResponseMessage> ScheduleAsync(Guid organizationId, string? username, object body) =>
        PostAsync($"/api/v1/orgs/{organizationId}/scheduled-messages", username, body);

    protected async Task<JsonNode> ScheduledAsync(Guid organizationId, string username, Guid conversationId, string text, TimeSpan lead)
    {
        using var response = await ScheduleAsync(organizationId, username, new { conversationId, text, sendAt = At(lead) });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadJsonAsync(response);
    }

    protected Task<HttpResponseMessage> ListScheduledAsync(Guid organizationId, string? username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/scheduled-messages{query}", username);

    protected Task<HttpResponseMessage> PatchScheduledAsync(Guid organizationId, Guid id, string? username, object body) =>
        SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/scheduled-messages/{id}", username, body);

    protected Task<HttpResponseMessage> DeleteScheduledAsync(Guid organizationId, Guid id, string? username) =>
        SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/scheduled-messages/{id}", username, null);

    protected Task<HttpResponseMessage> SendNowScheduledAsync(Guid organizationId, Guid id, string? username) =>
        PostAsync($"/api/v1/orgs/{organizationId}/scheduled-messages/{id}/send-now", username, new { });

    protected async Task<string[]> ListedIdsAsync(Guid organizationId, string username)
    {
        using var response = await ListScheduledAsync(organizationId, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await ReadJsonAsync(response))["items"]!.AsArray().Select(item => item!["id"]!.GetValue<string>())];
    }

    /// <summary>Runs one batch of the dispatch job as the maintenance role at the fake clock's time and returns the rows it handled.</summary>
    internal async Task<int> DispatchAsync(int batchSize = ScheduledDispatchJob.DefaultBatchSize)
    {
        var job = new ScheduledDispatchJob(Time, NullLogger<ScheduledDispatchJob>.Instance, batchSize);
        await using var connection = await OpenMaintenanceAsync();
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        var handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
        return handled;
    }

    internal async Task<int> RetentionAsync()
    {
        var job = new ScheduledRetentionJob(Time, NullLogger<ScheduledRetentionJob>.Instance);
        await using var connection = await OpenMaintenanceAsync();
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        var handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
        await transaction.CommitAsync(CancellationToken);
        return handled;
    }

    /// <summary>Delivers the due events of the organization to the consumer.</summary>
    internal Task<int> DeliverDueAsync(Guid organizationId) => PumpAsync<ScheduledMessageDue, ScheduledMessageDueHandler>(organizationId);

    /// <summary>Claims what is due and sends it, the way the worker does.</summary>
    internal async Task RunDueAsync(Guid organizationId)
    {
        await DispatchAsync();
        await DeliverDueAsync(organizationId);
    }

    protected async Task<NpgsqlConnection> OpenMaintenanceAsync()
    {
        var connection = new NpgsqlConnection(Database.MaintenanceConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }

    protected async Task<(string Status, string? FailureCode)> StoredStateAsync(Guid id)
    {
        var row = await QuerySingleAsync("SELECT status, failure_code FROM messaging.scheduled_messages WHERE id = $1", id);
        return ((string)row[0]!, row[1] as string);
    }

    /// <summary>Closes the author's membership without the leave route, which now erases their drafts: the draft stays and the send is refused when it is due.</summary>
    protected Task LoseAccessAsync(Guid draftId) => ExecuteAsync(
        "UPDATE messaging.conversation_members m SET left_at = now() FROM messaging.scheduled_messages s WHERE s.id = $1 AND m.conversation_id = s.conversation_id AND m.account_id = s.account_id",
        draftId);

    protected async Task<long> CountRowsAsync(Guid id) =>
        (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.scheduled_messages WHERE id = $1", id))[0]!;

    protected async Task<JsonNode[]> MessagesOfAsync(Guid organizationId, Guid conversationId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await ReadJsonAsync(response))["items"]!.AsArray().Select(item => item!)];
    }

    /// <summary>The time zones the cell's copy of the statuses holds, by account.</summary>
    internal sealed class FakeAccountTimeZones : IAccountTimeZones
    {
        private readonly Dictionary<Guid, string> _zones = [];

        public void Set(Guid accountId, string zone) => _zones[accountId] = zone;

        public Task<IReadOnlyDictionary<Guid, string>> ReadAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(accountIds.Where(_zones.ContainsKey).ToDictionary(id => id, id => _zones[id]));
    }
}
