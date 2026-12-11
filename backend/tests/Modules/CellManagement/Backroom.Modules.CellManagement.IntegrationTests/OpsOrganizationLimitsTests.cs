using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Backroom.BuildingBlocks.Presentation.Authentication;
using Backroom.Modules.CellManagement.Presentation;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.CellManagement.IntegrationTests;

/// <summary>
/// <c>PUT /api/v1/ops/organizations/{id}/limits</c> (docs/contracts/phase-2.md, flow 12): only operations with role <c>ops</c> and a
/// one-time-password sign-in set an organization's plan limits; the values are validated, stored with a version that grows by one
/// for each change, queued for the organization's cell in the same transaction, and every call is an audit event naming the
/// operator's account.
/// </summary>
[Trait("Category", "Privacy")]
public sealed class OpsOrganizationLimitsTests(PostgresDatabase database, KeycloakRealm keycloak) : IAsyncLifetime
{
    private static readonly string[] s_opsRoles = ["ops"];
    private static readonly string[] s_defaultRoles = ["default-roles-backroom"];
    private static readonly string[] s_otpMethods = ["pwd", "otp"];
    private static readonly string[] s_passwordMethods = ["pwd"];

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly AuditLogs _logs = new();
    private WebApplication _controlPlane = null!;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _controlPlane = await StartAsync(planLimits: true);

    public async ValueTask DisposeAsync()
    {
        await _controlPlane.DisposeAsync();
        _rsa.Dispose();
        _logs.Dispose();
    }

    [Fact]
    public async Task SetLimits_WithOperationsToken_StoresQueuesAndAuditsTheOperatorAsync()
    {
        var (organizationId, cellId) = await AddOrganizationAsync("active");
        var operatorId = Guid.CreateVersion7();

        using var first = await PutAsync(organizationId, """{"visibleHistoryDays":14,"fileQuotaBytes":5368709120}""", Token(opsRole: true, otp: true, operatorId));
        using var second = await PutAsync(organizationId, """{"visibleHistoryDays":null,"fileQuotaBytes":null}""", Token(opsRole: true, otp: true, operatorId));

        first.StatusCode.Should().Be(HttpStatusCode.OK);
        first.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await first.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        body.GetProperty("organizationId").GetGuid().Should().Be(organizationId);
        body.GetProperty("visibleHistoryDays").GetInt32().Should().Be(14);
        body.GetProperty("fileQuotaBytes").GetInt64().Should().Be(5368709120);
        body.GetProperty("version").GetString().Should().Be("1");
        var lifted = await second.Content.ReadFromJsonAsync<JsonElement>(CancellationToken);
        lifted.GetProperty("visibleHistoryDays").ValueKind.Should().Be(JsonValueKind.Null);
        lifted.GetProperty("version").GetString().Should().Be("2");

        (await StoredAsync(organizationId)).Should().Be(((int?)null, (long?)null, 2L));
        (await PendingMessagesAsync(cellId)).Should().Be(2, "one OrganizationLimitsChanged per change, queued for the organization's cell");
        _logs.Messages.Where(message => message.Contains("ops.organizations.limits.set", StringComparison.Ordinal)).Should().HaveCount(2)
            .And.AllSatisfy(audit => audit.Should().Contain(operatorId.ToString()).And.Contain(organizationId.ToString()).And.Contain("success"));
    }

    [Fact]
    public async Task SetLimits_ConcurrentChanges_GetDistinctVersionsAndEachIsQueuedAsync()
    {
        var (organizationId, cellId) = await AddOrganizationAsync("active");
        var token = Token(opsRole: true, otp: true, Guid.CreateVersion7());

        var responses = await Task.WhenAll(Enumerable.Range(1, 12).Select(async days =>
        {
            using var response = await PutAsync(organizationId, $$"""{"visibleHistoryDays":{{days}},"fileQuotaBytes":null}""", token);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("version").GetString()!;
        }));

        responses.Order(StringComparer.Ordinal).Should().BeEquivalentTo(Enumerable.Range(1, 12).Select(version => version.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        (await PendingMessagesAsync(cellId)).Should().Be(12);
        (await StoredAsync(organizationId)).Version.Should().Be(12L);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task SetLimits_WithoutOpsRoleOrOneTimePassword_IsForbiddenAuditedAndChangesNothingAsync(bool opsRole, bool otp)
    {
        var (organizationId, cellId) = await AddOrganizationAsync("active");

        using var response = await PutAsync(organizationId, """{"visibleHistoryDays":14,"fileQuotaBytes":null}""", Token(opsRole, otp, Guid.CreateVersion7()));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StoredAsync(organizationId)).Should().Be(((int?)null, (long?)null, 0L));
        (await PendingMessagesAsync(cellId)).Should().Be(0);
        _logs.Messages.Should().ContainSingle(message => message.Contains("ops.organizations.limits.set", StringComparison.Ordinal))
            .Which.Should().Contain("denied.forbidden");
    }

    [Fact]
    public async Task SetLimits_WithATokenOfAnOrganizationMember_IsForbiddenAsync()
    {
        var (organizationId, _) = await AddOrganizationAsync("active");

        // A member's token: the web client, no ops role, even with a one-time password.
        using var response = await PutAsync(organizationId, """{"visibleHistoryDays":1,"fileQuotaBytes":null}""", Token(opsRole: false, otp: true, Guid.CreateVersion7(), client: "web"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await StoredAsync(organizationId)).Version.Should().Be(0L);
    }

    [Fact]
    public async Task SetLimits_WithoutToken_IsUnauthorizedAsync()
    {
        var (organizationId, _) = await AddOrganizationAsync("active");

        using var response = await PutAsync(organizationId, """{"visibleHistoryDays":14,"fileQuotaBytes":null}""", token: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await StoredAsync(organizationId)).Version.Should().Be(0L);
        _logs.Messages.Should().ContainSingle(message => message.Contains("ops.organizations.limits.set", StringComparison.Ordinal))
            .Which.Should().Contain("denied.unauthenticated");
    }

    [Theory]
    [InlineData("""{"visibleHistoryDays":0,"fileQuotaBytes":null}""")]
    [InlineData("""{"visibleHistoryDays":3651,"fileQuotaBytes":null}""")]
    [InlineData("""{"visibleHistoryDays":-3,"fileQuotaBytes":null}""")]
    [InlineData("""{"visibleHistoryDays":null,"fileQuotaBytes":0}""")]
    [InlineData("""{"visibleHistoryDays":null,"fileQuotaBytes":-1}""")]
    public async Task SetLimits_WithValuesOutOfRange_IsBadRequestAuditedAndChangesNothingAsync(string body)
    {
        var (organizationId, cellId) = await AddOrganizationAsync("active");

        using var response = await PutAsync(organizationId, body, Token(opsRole: true, otp: true, Guid.CreateVersion7()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("code").GetString().Should().Be("directory.limits_invalid");
        (await StoredAsync(organizationId)).Should().Be(((int?)null, (long?)null, 0L));
        (await PendingMessagesAsync(cellId)).Should().Be(0);
        _logs.Messages.Should().ContainSingle(message => message.Contains("ops.organizations.limits.set", StringComparison.Ordinal))
            .Which.Should().Contain("invalid");
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("""{"visibleHistoryDays":"many","fileQuotaBytes":null}""")]
    [InlineData("""{"visibleHistoryDays":1.5,"fileQuotaBytes":null}""")]
    [InlineData("""{"visibleHistoryDays":99999999999,"fileQuotaBytes":null}""")]
    [InlineData("""{"visibleHistoryDays":null,"fileQuotaBytes":"big"}""")]
    [InlineData("not json")]
    [InlineData("[]")]
    public async Task SetLimits_WithAMissingOrMalformedBody_IsBadRequestAndChangesNothingAsync(string body)
    {
        var (organizationId, _) = await AddOrganizationAsync("active");

        using var response = await PutAsync(organizationId, body, Token(opsRole: true, otp: true, Guid.CreateVersion7()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("code").GetString().Should().Be("directory.limits_invalid");
        (await StoredAsync(organizationId)).Version.Should().Be(0L);
    }

    [Theory]
    [InlineData("provisioning")]
    [InlineData("failed")]
    public async Task SetLimits_ForAnOrganizationThatIsNotActive_IsNotFoundAsync(string status)
    {
        var (organizationId, cellId) = await AddOrganizationAsync(status);

        using var response = await PutAsync(organizationId, """{"visibleHistoryDays":14,"fileQuotaBytes":null}""", Token(opsRole: true, otp: true, Guid.CreateVersion7()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("code").GetString().Should().Be("directory.organization_not_found");
        (await PendingMessagesAsync(cellId)).Should().Be(0);
    }

    [Fact]
    public async Task SetLimits_ForAnUnknownOrganization_IsNotFoundAndAuditedAsRejectedAsync()
    {
        using var response = await PutAsync(Guid.CreateVersion7(), """{"visibleHistoryDays":14,"fileQuotaBytes":null}""", Token(opsRole: true, otp: true, Guid.CreateVersion7()));

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _logs.Messages.Should().ContainSingle(message => message.Contains("ops.organizations.limits.set", StringComparison.Ordinal))
            .Which.Should().Contain("rejected");
    }

    [Fact]
    public async Task SetLimits_WithAnIdThatIsNotAnOrganizationId_IsNotFoundAsync()
    {
        using var client = _controlPlane.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri("/api/v1/ops/organizations/not-an-id/limits", UriKind.Relative))
        {
            Content = new StringContent("""{"visibleHistoryDays":14,"fileQuotaBytes":null}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(opsRole: true, otp: true, Guid.CreateVersion7()));

        using var response = await client.SendAsync(request, CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadFromJsonAsync<JsonElement>(CancellationToken)).GetProperty("code").GetString().Should().Be("directory.organization_not_found");
    }

    [Fact]
    public async Task SetLimits_WithoutTheFeatureFlag_DoesNotExistAsync()
    {
        var (organizationId, _) = await AddOrganizationAsync("active");
        await using var controlPlane = await StartAsync(planLimits: false);
        using var client = controlPlane.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/ops/organizations/{organizationId}/limits", UriKind.Relative))
        {
            Content = new StringContent("""{"visibleHistoryDays":14,"fileQuotaBytes":null}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(opsRole: true, otp: true, Guid.CreateVersion7()));

        using var response = await client.SendAsync(request, CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await StoredAsync(organizationId)).Version.Should().Be(0L);
    }

    private async Task<WebApplication> StartAsync(bool planLimits)
    {
        var key = new RsaSecurityKey(_rsa) { KeyId = "ops-limits-test-key" };
        return await ControlPlaneUnderTest.StartAsync(
            database,
            keycloak,
            configureServices: services =>
            {
                services.AddLogging(logging => logging.AddProvider(_logs));
                // Development would throw on a bad request before the handler; production answers 400.
                services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.Configuration = new OpenIdConnectConfiguration { Issuer = keycloak.Url, SigningKeys = { key } });
            },
            configure: configuration => configuration[CellManagementEndpoints.PlanLimitsFlag] = planLimits ? "true" : "false");
    }

    private string Token(bool opsRole, bool otp, Guid accountId, string client = "ops")
    {
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = keycloak.Url,
            Audience = Audiences.ControlPlane,
            IssuedAt = now.AddMinutes(-1),
            NotBefore = now.AddMinutes(-1),
            Expires = now.AddMinutes(5),
            Claims = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [KeycloakClaims.Subject] = accountId.ToString(),
                [KeycloakClaims.SessionId] = "session-1",
                [KeycloakClaims.AuthorizedParty] = client,
                [KeycloakClaims.TokenType] = KeycloakClaims.AccessTokenType,
                [KeycloakClaims.RealmAccess] = new Dictionary<string, object> { ["roles"] = opsRole ? s_opsRoles : s_defaultRoles },
                [KeycloakClaims.AuthenticationMethods] = otp ? s_otpMethods : s_passwordMethods,
            },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = "ops-limits-test-key" }, SecurityAlgorithms.RsaSha256),
        });
    }

    private async Task<HttpResponseMessage> PutAsync(Guid organizationId, string body, string? token)
    {
        using var client = _controlPlane.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/v1/ops/organizations/{organizationId}/limits", UriKind.Relative))
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request, CancellationToken);
    }

    private async Task<(Guid OrganizationId, string CellId)> AddOrganizationAsync(string status)
    {
        var cellId = (await TestCell.ProvisionAsync(_controlPlane, CancellationToken)).CellId;
        var organizationId = Guid.CreateVersion7();
        await using var dataSource = NpgsqlDataSource.Create(database.SuperuserConnectionString);
        await using var command = dataSource.CreateCommand(
            "INSERT INTO directory.organizations (id, name, region, cell_id, status, created_by, created_at) VALUES ($1, 'Acme', 'eu', $2, $3, $1, now())");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = cellId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = status });
        await command.ExecuteNonQueryAsync(CancellationToken);
        return (organizationId, cellId);
    }

    private async Task<(int? Days, long? Bytes, long Version)> StoredAsync(Guid organizationId)
    {
        await using var dataSource = NpgsqlDataSource.Create(database.SuperuserConnectionString);
        await using var command = dataSource.CreateCommand("SELECT visible_history_days, file_quota_bytes, limits_version FROM directory.organizations WHERE id = $1");
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        (await reader.ReadAsync(CancellationToken)).Should().BeTrue();
        return (
            await reader.IsDBNullAsync(0, CancellationToken) ? null : reader.GetInt32(0),
            await reader.IsDBNullAsync(1, CancellationToken) ? null : reader.GetInt64(1),
            reader.GetInt64(2));
    }

    private async Task<long> PendingMessagesAsync(string cellId)
    {
        await using var dataSource = NpgsqlDataSource.Create(database.SuperuserConnectionString);
        await using var command = dataSource.CreateCommand(
            "SELECT count(*) FROM cell_management.outbound_messages WHERE cell_id = $1 AND type = 'OrganizationLimitsChanged' AND acked_at IS NULL AND rejected_code IS NULL");
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = cellId });
        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }
}
