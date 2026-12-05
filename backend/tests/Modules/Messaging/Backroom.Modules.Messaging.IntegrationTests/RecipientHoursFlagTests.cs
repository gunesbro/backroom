using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The off-hours route is behind <c>Features:DirectMessages</c> (docs/contracts/phase-2.md, "Server details (step 18)").</summary>
[Collection(CellCollection.Name)]
public sealed class RecipientHoursFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    protected override bool DirectMessagesEnabled => false;

    [Fact]
    public async Task RecipientHours_WithDirectMessagesOff_AnswersUnavailableAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/dms/{Guid.NewGuid()}/recipient-hours", Alice);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(response)).Should().Be("messaging.direct_messages_unavailable");
    }
}
