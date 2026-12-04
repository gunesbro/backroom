using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The unread filter needs read state; with <c>Features:ReadState</c> off it is a 400 with the reason <c>unread_unavailable</c>.</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarReadStateOffTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    protected override bool ReadStateEnabled => false;

    [Fact]
    public async Task Filter_Unread_WithReadStateOff_ReturnsBadRequestAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        using var response = await ListAsync(organizationId, Alice, "?filter=unread");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        (problem["code"]!.GetValue<string>(), problem["reason"]!.GetValue<string>()).Should().Be(("messaging.filter_invalid", "unread_unavailable"));
    }
}
