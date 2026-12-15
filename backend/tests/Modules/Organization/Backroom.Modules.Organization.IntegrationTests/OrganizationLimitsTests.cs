using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Application.Persistence;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.BuildingBlocks.Presentation.Authentication;
using Backroom.Modules.Organization.Application.Limits;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Organization.Infrastructure;
using Backroom.Modules.Organization.Infrastructure.Invitations;
using Backroom.Modules.Organization.Presentation;
using Backroom.Modules.Permissions.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Organization.IntegrationTests;

/// <summary>
/// The plan limits of an organization (docs/contracts/phase-2.md, flow 12, "Server details (step 20, limit settings)"): stored with a
/// version that only moves forward, announced through the outbox in the same transaction, read back for members only, and never
/// visible across organizations (row-level security). Members have no way to change them.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class OrganizationLimitsTests(PostgresDatabase database, KeycloakRealm keycloak) : IAsyncLifetime
{
    private const string Alice = "alice@example.test";
    private const string Bob = "bob@example.test";

    private WebApplication _cell = null!;
    private HttpClient _client = null!;
    private string _cellId = null!;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await OrganizationSchema.MigrateOnceAsync(database, CancellationToken);
        _cellId = await keycloak.CreateCellScopeAsync();
        _cell = await StartCellAsync(planLimits: true);
        _client = _cell.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _cell.DisposeAsync();
    }

    [Fact]
    public async Task GetLimits_ForANewOrganization_AreUnlimitedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        using var response = await GetLimitsAsync(organizationId, Alice);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = (await ReadJsonAsync(response)).AsObject();
        body.Select(property => property.Key).Should().BeEquivalentTo(["visibleHistoryDays", "fileQuotaBytes", "usage"], "the owner manages settings, so the usage is there");
        body["visibleHistoryDays"].Should().BeNull();
        body["fileQuotaBytes"].Should().BeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task Apply_ANewerVersion_StoresTheLimitsAndShowsThemToMembersAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        // Reading first fills this node's copy; the change must drop it.
        (await GetLimitsAsync(organizationId, Alice)).Dispose();

        var result = await ApplyAsync(organizationId, new PlanLimits(14, 5_368_709_120), version: 1);

        result.IsSuccess.Should().BeTrue();
        using var response = await GetLimitsAsync(organizationId, Alice);
        var body = await ReadJsonAsync(response);
        body["visibleHistoryDays"]!.GetValue<int>().Should().Be(14);
        body["fileQuotaBytes"]!.GetValue<long>().Should().Be(5_368_709_120);
        (await QuerySingleAsync("SELECT visible_history_days, file_quota_bytes, limits_version FROM organization.organizations WHERE id = $1", organizationId))
            .Should().Equal(14, 5_368_709_120L, 1L);
    }

    [Fact]
    public async Task Apply_ANewerVersion_WritesTheEventInTheSameTransactionAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        (await ApplyAsync(organizationId, new PlanLimits(30, null), version: 3)).IsSuccess.Should().BeTrue();

        var events = (await OutboxAsync(organizationId)).Where(entry => entry.Type == OrganizationLimitsChangedEvent.EventType).ToList();
        events.Should().ContainSingle();
        var payload = events[0].Payload.AsObject();
        payload.Select(property => property.Key).Should().BeEquivalentTo(
            ["event_id", "org_id", "occurred_at", "visible_history_days", "file_quota_bytes", "version", "history_changed", "actor"],
            "the event carries the limits and no visible-from moment (it is computed) and no operator identity");
        payload["org_id"]!.GetValue<Guid>().Should().Be(organizationId);
        payload["visible_history_days"]!.GetValue<int>().Should().Be(30);
        payload["file_quota_bytes"].Should().BeNull();
        payload["version"]!.GetValue<long>().Should().Be(3);
        payload["actor"]!.GetValue<string>().Should().Be("operations");
    }

    [Theory]
    [InlineData(null, null, 14, null, true)]
    [InlineData(14, 1000L, 14, 5000L, false)]
    [InlineData(14, null, 30, null, true)]
    [InlineData(14, null, null, null, true)]
    [InlineData(null, 1000L, null, null, false)]
    public async Task Apply_Event_SaysWhetherTheVisibleHistoryChangedAsync(int? oldDays, long? oldBytes, int? newDays, long? newBytes, bool historyChanged)
    {
        var organizationId = await ProvisionForAsync(Alice);
        (await ApplyAsync(organizationId, new PlanLimits(oldDays, oldBytes), version: 1)).IsSuccess.Should().BeTrue();

        (await ApplyAsync(organizationId, new PlanLimits(newDays, newBytes), version: 2)).IsSuccess.Should().BeTrue();

        var events = (await OutboxAsync(organizationId)).Where(entry => entry.Type == OrganizationLimitsChangedEvent.EventType).ToList();
        events.Should().HaveCount(2);
        events[1].Payload["history_changed"]!.GetValue<bool>().Should().Be(historyChanged, "only a change of the visible days moves the boundary clients must resync for");
    }

    [Fact]
    public async Task Apply_TheCachedCopy_IsDroppedOnlyAfterTheCommitAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        (await GetLimitsAsync(organizationId, Alice)).Dispose();
        var cache = _cell.Services.GetRequiredService<OrganizationLimitsCache>();
        cache.TryGet(organizationId, out _).Should().BeTrue();

        await using var scope = _cell.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<OrganizationContext>().Enter(organizationId);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(CancellationToken);
        (await scope.ServiceProvider.GetRequiredService<IOrganizationLimitsApplication>().ApplyAsync(new PlanLimits(7, null), 1, CancellationToken)).IsSuccess.Should().BeTrue();
        cache.TryGet(organizationId, out _).Should().BeTrue("the change is not committed yet");
        await unitOfWork.CommitAsync(CancellationToken);
        await scope.ServiceProvider.GetRequiredService<AfterCommitActions>().RunAsync(CancellationToken);

        cache.TryGet(organizationId, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Apply_AnOlderOrTheSameVersion_ChangesNothingAndWritesNoEventAsync(long version)
    {
        var organizationId = await ProvisionForAsync(Alice);
        (await ApplyAsync(organizationId, new PlanLimits(30, 1000), version: 2)).IsSuccess.Should().BeTrue();

        var result = await ApplyAsync(organizationId, new PlanLimits(7, 5), version);

        result.IsSuccess.Should().BeTrue("a resend or a late message is acknowledged, not refused");
        (await QuerySingleAsync("SELECT visible_history_days, file_quota_bytes, limits_version FROM organization.organizations WHERE id = $1", organizationId))
            .Should().Equal(30, 1000L, 2L);
        (await OutboxAsync(organizationId)).Count(entry => entry.Type == OrganizationLimitsChangedEvent.EventType).Should().Be(1);
    }

    [Fact]
    public async Task Apply_AVersionThatLiftsTheLimits_StoresUnlimitedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        (await ApplyAsync(organizationId, new PlanLimits(14, 5), version: 1)).IsSuccess.Should().BeTrue();

        (await ApplyAsync(organizationId, PlanLimits.Unlimited, version: 2)).IsSuccess.Should().BeTrue();

        using var response = await GetLimitsAsync(organizationId, Alice);
        var body = await ReadJsonAsync(response);
        body["visibleHistoryDays"].Should().BeNull();
        body["fileQuotaBytes"].Should().BeNull();
    }

    [Theory]
    [InlineData(0, null, 1)]
    [InlineData(3651, null, 1)]
    [InlineData(-1, null, 1)]
    [InlineData(null, 0L, 1)]
    [InlineData(null, -5L, 1)]
    [InlineData(14, null, 0)]
    public async Task Apply_WithValuesOutOfRange_IsRefusedAndStoresNothingAsync(int? days, long? bytes, long version)
    {
        var organizationId = await ProvisionForAsync(Alice);

        var result = await ApplyAsync(organizationId, new PlanLimits(days, bytes), version);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("organization.limits_invalid");
        (await QuerySingleAsync("SELECT limits_version FROM organization.organizations WHERE id = $1", organizationId)).Should().Equal(0L);
        (await OutboxAsync(organizationId)).Should().NotContain(entry => entry.Type == OrganizationLimitsChangedEvent.EventType);
    }

    [Fact]
    public async Task Apply_ForAnOrganizationThisCellDoesNotKnow_IsNotFoundSoTheCallerRetriesAsync()
    {
        var result = await ApplyAsync(Guid.CreateVersion7(), new PlanLimits(14, null), version: 1);

        result.IsSuccess.Should().BeFalse();
        result.Error!.Code.Should().Be("organization.not_found");
        result.Error.Kind.Should().Be(Backroom.BuildingBlocks.Domain.Errors.ErrorKind.NotFound);
    }

    [Fact]
    public async Task GetLimits_WithManageSettings_ShowsTheFileUsageAndMembersWithoutItDoNotAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await ApplyAsync(organizationId, new PlanLimits(null, 5_000), version: 1);
        var bob = Guid.Parse(await keycloak.UserIdAsync(Bob));
        await using (var connection = new NpgsqlConnection(database.SuperuserConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var insert = new NpgsqlCommand("INSERT INTO organization.members (org_id, account_id, display_name, email, locale, status, version, joined_at) VALUES ($1, $2, 'Bob', 'bob@example.test', 'en-US', 'active', 1, now())", connection);
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = bob });
            await insert.ExecuteNonQueryAsync(CancellationToken);
        }

        using var owner = await GetLimitsAsync(organizationId, Alice);
        using var member = await GetLimitsAsync(organizationId, Bob);

        var usage = (await ReadJsonAsync(owner))["usage"]!;
        usage["usedBytes"]!.GetValue<long>().Should().Be(FixedFileUsage.Bytes);
        usage["quotaBytes"]!.GetValue<long>().Should().Be(5_000);
        member.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(member)).AsObject().ContainsKey("usage").Should().BeFalse("only organization.manage-settings sees the usage");
    }

    [Fact]
    public async Task Provisioning_RunsTheRegisteredHooksOnceForANewOrganizationAsync()
    {
        var hook = _cell.Services.GetRequiredService<RecordingProvisionedHook>();
        var organizationId = await ProvisionForAsync(Alice);
        await InOrganizationAsync(organizationId, async services => (await services.GetRequiredService<IOrganizationProvisioning>().ProvisionAsync(
            new NewOrganization(organizationId, "Acme", Guid.Parse(await keycloak.UserIdAsync(Alice)), Alice, Alice, "en-US"), CancellationToken)).IsSuccess.Should().BeTrue());

        hook.Organizations.Count(id => id == organizationId).Should().Be(1, "a repeated provisioning changes nothing");
    }

    [Fact]
    public async Task GetLimits_OfAnotherOrganization_AreNeverVisibleAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var second = await ProvisionForAsync(Bob);
        (await ApplyAsync(first, new PlanLimits(14, 100), version: 1)).IsSuccess.Should().BeTrue();

        // Bob's own organization is unlimited; Alice's limits are not his, and he cannot read hers.
        using var own = await GetLimitsAsync(second, Bob);
        using var foreign = await GetLimitsAsync(first, Bob);

        (await ReadJsonAsync(own))["visibleHistoryDays"].Should().BeNull();
        foreign.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadJsonAsync(foreign))["code"]!.GetValue<string>().Should().Be("organization.not_found");
    }

    [Fact]
    public async Task Reader_InAnotherOrganizationsContext_NeverSeesTheLimitsOfTheFirstAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var second = await ProvisionForAsync(Bob);
        (await ApplyAsync(first, new PlanLimits(14, 100), version: 1)).IsSuccess.Should().BeTrue();

        var seenFromSecond = PlanLimits.Unlimited;
        await InOrganizationAsync(second, async services => seenFromSecond = await services.GetRequiredService<IOrganizationLimits>().GetAsync(CancellationToken));

        seenFromSecond.Should().Be(PlanLimits.Unlimited);
        // Applying in the second organization's context (the organization comes from the context, never from the message) leaves the first one alone.
        (await ApplyAsync(second, new PlanLimits(1, 1), version: 99)).IsSuccess.Should().BeTrue();
        (await QuerySingleAsync("SELECT limits_version FROM organization.organizations WHERE id = $1", first)).Should().Equal(1L);
        (await QuerySingleAsync("SELECT limits_version FROM organization.organizations WHERE id = $1", second)).Should().Equal(99L);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Limits_CannotBeChangedByAMember_NotEvenTheOwnerAsync(string method)
    {
        var organizationId = await ProvisionForAsync(Alice);
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri($"/api/v1/orgs/{organizationId}/settings/limits", UriKind.Relative))
        {
            Content = new StringContent("""{"visibleHistoryDays":1,"fileQuotaBytes":1}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(Alice));

        using var response = await _client.SendAsync(request, CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        (await QuerySingleAsync("SELECT limits_version FROM organization.organizations WHERE id = $1", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Limits_CannotBeSetThroughTheDatabaseOutsideTheRangeAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        var act = () => ExecuteAsync("UPDATE organization.organizations SET visible_history_days = 3651 WHERE id = $1", organizationId);

        await act.Should().ThrowAsync<PostgresException>().Where(exception => exception.SqlState == "23514");
    }

    [Fact]
    public async Task GetLimits_WithoutTheFeatureFlag_DoesNotExistAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await using var cell = await StartCellAsync(planLimits: false);
        using var client = cell.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"/api/v1/orgs/{organizationId}/settings/limits", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(Alice));

        using var response = await client.SendAsync(request, CancellationToken);
        using var organization = await GetAsync($"/api/v1/orgs/{organizationId}", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        organization.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task GetLimits_WithoutAToken_IsUnauthorizedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        using var response = await _client.GetAsync(new Uri($"/api/v1/orgs/{organizationId}/settings/limits", UriKind.Relative), CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void Cache_KeepsAnEntryForTheExpiryAtMost_AndDropsItOnInvalidation()
    {
        var clock = new FakeTimeProvider();
        var cache = new OrganizationLimitsCache(clock);
        var organizationId = Guid.CreateVersion7();
        cache.Set(organizationId, new PlanLimits(14, null));

        cache.TryGet(organizationId, out var cached).Should().BeTrue();
        cached.Should().Be(new PlanLimits(14, null));
        clock.Advance(IOrganizationLimits.MaxStaleness - TimeSpan.FromSeconds(1));
        cache.TryGet(organizationId, out _).Should().BeTrue();
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.TryGet(organizationId, out _).Should().BeFalse("the contract allows at most 60 seconds and this cache keeps 30");
        IOrganizationLimits.MaxStaleness.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(60));

        cache.Set(organizationId, PlanLimits.Unlimited);
        cache.Invalidate(organizationId);
        cache.TryGet(organizationId, out _).Should().BeFalse();
    }

    [Fact]
    public void Cache_NeverHoldsMoreThanTheLimit()
    {
        var clock = new FakeTimeProvider();
        var cache = new OrganizationLimitsCache(clock);

        for (var count = 0; count < OrganizationLimitsCache.MaxEntries + 500; count++)
        {
            cache.Set(Guid.CreateVersion7(), new PlanLimits(1, null));
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        cache.Count.Should().BeLessThanOrEqualTo(OrganizationLimitsCache.MaxEntries);
    }

    private async Task<WebApplication> StartCellAsync(bool planLimits)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Configuration["Authentication:Authority"] = keycloak.Url;
        builder.Configuration["Database:ConnectionString"] = database.ApplicationConnectionString();
        builder.Configuration[OrganizationEndpoints.PlanLimitsFlag] = planLimits ? "true" : "false";
        builder.AddAccessTokenAuthentication(Audiences.Cell(_cellId), [KeycloakClients.Web, KeycloakClients.Desktop]);
        builder.Services.AddDatabaseSession().BindConfiguration(DatabaseOptions.SectionName);
        builder.Services.AddPermissions();
        builder.Services.AddOrganization();
        builder.Services.AddScoped<IOrganizationFileUsage, FixedFileUsage>();
        builder.Services.AddSingleton<RecordingProvisionedHook>();
        builder.Services.AddScoped<IOrganizationProvisionedHook>(provider => provider.GetRequiredService<RecordingProvisionedHook>());
        // The outbox the event is written to (the module registers it with the invitations, which need keys).
        builder.Configuration[$"{InvitationKeyOptions.SectionName}:CurrentVersion"] = "1";
        builder.Configuration[$"{InvitationKeyOptions.SectionName}:Keys:1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        builder.Services.AddOrganizationInvitations().BindConfiguration(InvitationKeyOptions.SectionName);
        builder.Services.AddOrganizationEndpoints();

        var cell = builder.Build();
        cell.UseAuthentication();
        cell.UseAuthorization();
        cell.UseRateLimiter();
        cell.MapOrganizationEndpoints();
        await cell.StartAsync(CancellationToken);
        return cell;
    }

    private async Task<Backroom.BuildingBlocks.Domain.Errors.Result> ApplyAsync(Guid organizationId, PlanLimits limits, long version)
    {
        var result = default(Backroom.BuildingBlocks.Domain.Errors.Result);
        await using var scope = _cell.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<OrganizationContext>().Enter(organizationId);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(CancellationToken);
        result = await scope.ServiceProvider.GetRequiredService<IOrganizationLimitsApplication>().ApplyAsync(limits, version, CancellationToken);
        if (result.IsSuccess)
        {
            await unitOfWork.CommitAsync(CancellationToken);
            await scope.ServiceProvider.GetRequiredService<AfterCommitActions>().RunAsync(CancellationToken);
        }
        else
        {
            await unitOfWork.RollbackAsync(CancellationToken);
        }

        return result;
    }

    private async Task InOrganizationAsync(Guid organizationId, Func<IServiceProvider, Task> work)
    {
        await using var scope = _cell.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<OrganizationContext>().Enter(organizationId);
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(CancellationToken);
        await work(scope.ServiceProvider);
        await unitOfWork.CommitAsync(CancellationToken);
    }

    private async Task<Guid> ProvisionForAsync(string username)
    {
        var organizationId = Guid.CreateVersion7();
        var owner = Guid.Parse(await keycloak.UserIdAsync(username));
        await InOrganizationAsync(organizationId, async services =>
        {
            var result = await services.GetRequiredService<IOrganizationProvisioning>().ProvisionAsync(
                new NewOrganization(organizationId, "Acme", owner, username, username, "en-US"), CancellationToken);
            result.IsSuccess.Should().BeTrue();
        });
        return organizationId;
    }

    private async Task<string> TokenAsync(string username) =>
        (await keycloak.SignInAsync(username, $"openid cell:{_cellId}")).AccessToken;

    private Task<HttpResponseMessage> GetLimitsAsync(Guid organizationId, string username) =>
        GetAsync($"/api/v1/orgs/{organizationId}/settings/limits", username);

    private async Task<HttpResponseMessage> GetAsync(string path, string username)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(username));
        return await _client.SendAsync(request, CancellationToken);
    }

    private static async Task<JsonNode> ReadJsonAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(CancellationToken))!;

    private async Task<IReadOnlyList<(string Type, JsonNode Payload)>> OutboxAsync(Guid organizationId)
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT event_type, payload FROM organization.outbox WHERE org_id = $1 ORDER BY id", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        var events = new List<(string, JsonNode)>();
        while (await reader.ReadAsync(CancellationToken))
        {
            events.Add((reader.GetString(0), JsonNode.Parse(Encoding.UTF8.GetString(reader.GetFieldValue<byte[]>(1)))!));
        }

        return events;
    }

    [SuppressMessage("Security", "CA2100", Justification = "The SQL is a constant of this test class; values are parameters.")]
    private async Task<object?[]> QuerySingleAsync(string sql, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).Should().BeTrue();
        var values = new object?[reader.FieldCount];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = await reader.IsDBNullAsync(index, CancellationToken) ? null : reader.GetValue(index);
        }

        return values;
    }

    [SuppressMessage("Security", "CA2100", Justification = "The SQL is a constant of this test class; values are parameters.")]
    private async Task ExecuteAsync(string sql, params object[] parameters)
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = parameter });
        }

        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}

internal sealed class FixedFileUsage : IOrganizationFileUsage
{
    public const long Bytes = 4_200;

    public Task<long?> GetCountedBytesAsync(CancellationToken cancellationToken) => Task.FromResult<long?>(Bytes);
}

internal sealed class RecordingProvisionedHook : IOrganizationProvisionedHook
{
    private readonly System.Collections.Concurrent.ConcurrentBag<Guid> _organizations = [];

    public IReadOnlyCollection<Guid> Organizations => _organizations;

    public Task OnProvisionedAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        _organizations.Add(organizationId);
        return Task.CompletedTask;
    }
}
