using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Backroom.BuildingBlocks.Application.Persistence;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.ControlPlane.Contracts.V1;
using Backroom.Modules.CellManagement.Contracts;
using Backroom.Modules.CellManagement.Presentation;
using Backroom.Modules.ControlPlaneConnector.Infrastructure.Link;
using Backroom.Modules.Directory.Contracts;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Organization.Infrastructure;
using Backroom.Modules.Permissions.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.CellManagement.IntegrationTests;

/// <summary>
/// Plan limits over the link (docs/contracts/phase-2.md, flow 12): what operations set in the control plane reaches the organization's
/// cell as <c>OrganizationLimitsChanged</c>, which the cell applies only for a newer version (acknowledging an older one without any
/// change), refuses for good when it is not valid, retries while it does not know the organization, and which <c>FullSync</c> repeats
/// for every organization that has limits, so a lost message is repaired. Behind <c>Features:PlanLimits</c>: without the handler the
/// control plane keeps the message.
/// </summary>
[Collection(LinkWorkerCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class OrganizationLimitsLinkTests(PostgresDatabase database, KeycloakRealm keycloak) : IAsyncLifetime
{
    private WebApplication _controlPlane = null!;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _controlPlane = await ControlPlaneUnderTest.StartAsync(
            database, keycloak, configure: configuration => configuration[CellManagementEndpoints.PlanLimitsFlag] = "true");

    public async ValueTask DisposeAsync() => await _controlPlane.DisposeAsync();

    [Fact]
    public async Task SetLimits_ByOperations_ReachesTheCellStoresThemAndPublishesTheEventAsync()
    {
        await using var cell = await StartCellAsync();
        var organizationId = await ProvisionAsync(cell);

        var stored = await SetLimitsAsync(organizationId, 14, 5_368_709_120);

        stored.Version.Should().Be(1);
        await WaitUntilAsync(async () => await PendingMessagesAsync(cell.CellId) == 0);
        (await CellLimitsAsync(organizationId)).Should().Be((14, 5_368_709_120L, 1L));
        (await EventsAsync(organizationId)).Should().Be(1, "the cell writes organization.limits-changed.v1 in the transaction that stores the limits");
    }

    [Fact]
    public async Task SetLimits_ThenLifted_TheCellFollowsEachVersionAsync()
    {
        await using var cell = await StartCellAsync();
        var organizationId = await ProvisionAsync(cell);

        await SetLimitsAsync(organizationId, 14, 100);
        await SetLimitsAsync(organizationId, null, null);

        await WaitUntilAsync(async () => await PendingMessagesAsync(cell.CellId) == 0);
        (await CellLimitsAsync(organizationId)).Should().Be((null, null, 2L));
        (await EventsAsync(organizationId)).Should().Be(2);
    }

    [Fact]
    public async Task OrganizationLimitsChanged_WithAnOlderVersion_IsAcknowledgedAndChangesNothingAsync()
    {
        await using var cell = await StartCellAsync();
        var organizationId = await ProvisionAsync(cell);
        await SetLimitsAsync(organizationId, 30, 1000);
        await SetLimitsAsync(organizationId, 31, 1001);
        await WaitUntilAsync(async () => await PendingMessagesAsync(cell.CellId) == 0);

        var late = await EnqueueAsync(cell.CellId, Message(organizationId, days: 7, bytes: 5, version: 1));
        var same = await EnqueueAsync(cell.CellId, Message(organizationId, days: 7, bytes: 5, version: 2));

        await WaitUntilAsync(async () => await StateAsync(late) == "acked" && await StateAsync(same) == "acked");
        (await CellLimitsAsync(organizationId)).Should().Be((31, 1001L, 2L));
        (await EventsAsync(organizationId)).Should().Be(2, "an older or repeated version publishes nothing");
    }

    [Theory]
    [InlineData(3651u, 0ul, 1ul)]
    [InlineData(14u, 0ul, 0ul)]
    [InlineData(14u, ulong.MaxValue, 1ul)]
    public async Task OrganizationLimitsChanged_WithInvalidValues_IsRefusedForGoodAsync(uint days, ulong bytes, ulong version)
    {
        await using var cell = await StartCellAsync();
        var organizationId = await ProvisionAsync(cell);

        var messageId = await EnqueueAsync(cell.CellId, new OrganizationLimitsChanged
        {
            OrganizationId = organizationId.ToString("D"),
            VisibleHistoryDays = days,
            FileQuotaBytes = bytes,
            Version = version,
        });

        await WaitUntilAsync(async () => await StateAsync(messageId) == "organization.limits_invalid");
        (await CellLimitsAsync(organizationId)).Should().Be((null, null, 0L));
        (await EventsAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task OrganizationLimitsChanged_ForAnOrganizationTheCellDoesNotHaveYet_IsRetriedAsync()
    {
        await using var cell = await StartCellAsync();

        var messageId = await EnqueueAsync(cell.CellId, Message(Guid.CreateVersion7(), days: 14, bytes: null, version: 1));

        await WaitUntilAsync(async () => await AttemptsAsync(messageId) >= 1);
        (await StateAsync(messageId)).Should().Be("pending", "a missing prerequisite is a retryable Nack, never an Ack");
    }

    [Fact]
    public async Task OrganizationLimitsChanged_WithoutTheFeatureFlag_IsKeptByTheControlPlaneAsync()
    {
        await using var cell = await StartCellAsync(handler: false);
        var organizationId = await ProvisionAsync(cell);

        var messageId = await EnqueueAsync(cell.CellId, Message(organizationId, days: 14, bytes: null, version: 1));

        await WaitUntilAsync(async () => await AttemptsAsync(messageId) >= 1);
        (await StateAsync(messageId)).Should().Be("pending", "the cell has no handler for the type, so it answers a retryable link.not_ready");
        (await CellLimitsAsync(organizationId)).Should().Be((null, null, 0L));
    }

    [Fact]
    public async Task FullSync_RepairsALostMessageForTheOrganizationsThatHaveLimitsAsync()
    {
        await using var cell = await StartCellAsync(connect: false);
        var withLimits = await ProvisionAsync(cell);
        var without = await ProvisionAsync(cell);
        await AddDirectoryOrganizationAsync(without, cell.CellId);
        await SetLimitsAsync(withLimits, 14, 5000);
        // The message is lost: only the FullSync that follows the connect can bring the limits.
        await ExecuteAsync("DELETE FROM cell_management.outbound_messages WHERE cell_id = $1 AND type = 'OrganizationLimitsChanged'", cell.CellId);

        await cell.Link.StartAsync(CancellationToken);
        try
        {
            await WaitUntilAsync(async () => (await CellLimitsAsync(withLimits)) == (14, 5000L, 1L));
            (await CellLimitsAsync(without)).Should().Be((null, null, 0L), "an organization nobody set limits for is left alone");
            (await EventsAsync(withLimits)).Should().Be(1);
            (await EventsAsync(without)).Should().Be(0);
        }
        finally
        {
            await cell.Link.StopAsync(CancellationToken);
        }
    }

    [Fact]
    public async Task FullSync_NeverMovesALimitBackToAnOlderVersionAsync()
    {
        await using var cell = await StartCellAsync(connect: false);
        var organizationId = await ProvisionAsync(cell);
        await SetLimitsAsync(organizationId, 14, 5000);
        await ExecuteAsync("DELETE FROM cell_management.outbound_messages WHERE cell_id = $1 AND type = 'OrganizationLimitsChanged'", cell.CellId);
        // The cell already holds a newer version (the control plane's copy was restored from a backup, say).
        await ExecuteAsync("UPDATE organization.organizations SET visible_history_days = 3, file_quota_bytes = 3, limits_version = 9 WHERE id = $1", organizationId);

        await cell.Link.StartAsync(CancellationToken);
        try
        {
            await WaitUntilAsync(() => Task.FromResult(cell.Link.IsConnected));
            await Task.Delay(1500, CancellationToken);
            (await CellLimitsAsync(organizationId)).Should().Be((3, 3L, 9L));
            (await EventsAsync(organizationId)).Should().Be(0);
        }
        finally
        {
            await cell.Link.StopAsync(CancellationToken);
        }
    }

    private async Task<TestCell> StartCellAsync(bool handler = true, bool connect = true)
    {
        var cell = await TestCell.RegisterAsync(_controlPlane, keycloak, CancellationToken, database, configureServices: services =>
        {
            services.AddPermissions();
            services.AddOrganization();
            services.AddOrganizationInvitations().Configure(options =>
            {
                options.CurrentVersion = 1;
                options.Keys["1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            });
            if (handler)
            {
                services.AddScoped<IDownstreamHandler<OrganizationLimitsChanged>, OrganizationLimitsChangedHandler>();
                services.AddSingleton<FullSyncLimits>();
            }
        });
        if (connect)
        {
            await cell.Link.StartAsync(CancellationToken);
            await WaitUntilAsync(() => Task.FromResult(cell.Link.IsConnected));
        }

        return cell;
    }

    /// <summary>The organization in the cell and, for the control plane, in the directory (same id, assigned to this cell).</summary>
    private async Task<Guid> ProvisionAsync(TestCell cell)
    {
        var organizationId = Guid.CreateVersion7();
        var ownerId = Guid.CreateVersion7();
        await using (var scope = cell.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<BuildingBlocks.Application.Organizations.OrganizationContext>().Enter(organizationId);
            var session = scope.ServiceProvider.GetRequiredService<DatabaseSession>();
            await session.BeginAsync(CancellationToken);
            var result = await scope.ServiceProvider.GetRequiredService<IOrganizationProvisioning>().ProvisionAsync(
                new NewOrganization(organizationId, "Acme", ownerId, "Alice", "alice@example.test", "en-US"), CancellationToken);
            result.IsSuccess.Should().BeTrue();
            await session.CommitAsync(CancellationToken);
        }

        await AddDirectoryOrganizationAsync(organizationId, cell.CellId);
        return organizationId;
    }

    private Task AddDirectoryOrganizationAsync(Guid organizationId, string cellId) =>
        ExecuteAsync(
            "INSERT INTO directory.organizations (id, name, region, cell_id, status, created_by, created_at) VALUES ($1, 'Acme', 'eu', $2, 'active', $1, now()) ON CONFLICT DO NOTHING",
            organizationId, cellId);

    private async Task<OrganizationLimits> SetLimitsAsync(Guid organizationId, int? days, long? bytes)
    {
        await using var scope = _controlPlane.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IOrganizationLimitsAdmin>().SetAsync(organizationId, days, bytes, CancellationToken);
        return result.GetValueOrThrow();
    }

    private static OrganizationLimitsChanged Message(Guid organizationId, uint days, ulong? bytes, ulong version) => new()
    {
        OrganizationId = organizationId.ToString("D"),
        VisibleHistoryDays = days,
        FileQuotaBytes = bytes ?? 0,
        Version = version,
    };

    private async Task<Guid> EnqueueAsync(string cellId, OrganizationLimitsChanged message)
    {
        await using var scope = _controlPlane.Services.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.BeginAsync(CancellationToken);
        var messageId = await scope.ServiceProvider.GetRequiredService<ICellLinkOutbox>().EnqueueAsync(
            cellId, new ConnectResponse { OrganizationLimitsChanged = message }, CancellationToken);
        await unitOfWork.CommitAsync(CancellationToken);
        return messageId;
    }

    private async Task<(int? Days, long? Bytes, long Version)> CellLimitsAsync(Guid organizationId)
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT visible_history_days, file_quota_bytes, limits_version FROM organization.organizations WHERE id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).Should().BeTrue();
        return (
            await reader.IsDBNullAsync(0, CancellationToken) ? null : reader.GetInt32(0),
            await reader.IsDBNullAsync(1, CancellationToken) ? null : reader.GetInt64(1),
            reader.GetInt64(2));
    }

    private async Task<long> EventsAsync(Guid organizationId) =>
        await ScalarAsync<long>("SELECT count(*) FROM organization.outbox WHERE org_id = $1 AND event_type = 'organization.limits-changed.v1'", organizationId);

    private async Task<long> PendingMessagesAsync(string cellId) =>
        await ScalarAsync<long>(
            "SELECT count(*) FROM cell_management.outbound_messages WHERE cell_id = $1 AND type = 'OrganizationLimitsChanged' AND acked_at IS NULL AND rejected_code IS NULL", cellId);

    private async Task<string?> StateAsync(Guid messageId) =>
        await ScalarAsync<string>(
            "SELECT CASE WHEN acked_at IS NOT NULL THEN 'acked' WHEN rejected_code IS NOT NULL THEN rejected_code ELSE 'pending' END FROM cell_management.outbound_messages WHERE message_id = $1",
            messageId);

    private async Task<int> AttemptsAsync(Guid messageId) =>
        await ScalarAsync<int>("SELECT attempts FROM cell_management.outbound_messages WHERE message_id = $1", messageId);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        for (var attempt = 0; attempt < 150 && !await condition(); attempt++)
        {
            await Task.Delay(100, CancellationToken);
        }

        (await condition()).Should().BeTrue();
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "Test SQL is constant; values are parameters.")]
    private async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA2100", Justification = "Test SQL is constant; values are parameters.")]
    private async Task<T?> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return await command.ExecuteScalarAsync(CancellationToken) is T result ? result : default;
    }
}
