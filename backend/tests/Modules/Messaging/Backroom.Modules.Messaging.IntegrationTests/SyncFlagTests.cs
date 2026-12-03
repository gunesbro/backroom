using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary><c>Features:ActivityFeed</c> off (the default): both sync routes answer <c>404 messaging.sync_unavailable</c> to a member.</summary>
[Collection(CellCollection.Name)]
public sealed class SyncFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    protected override bool ActivityFeedEnabled => false;

    [Fact]
    public async Task Sync_WithTheFeedOff_AnswersNotFoundOnBothRoutesAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        await SeedFeedAsync(organizationId, bob, 1);

        using var delta = await SyncAsync(organizationId, Bob);
        using var deltaWithCursor = await SyncAsync(organizationId, Bob, $"?since={CursorOf(0)}&limit=9999");
        using var snapshot = await SnapshotAsync(organizationId, Bob);

        foreach (var response in new[] { delta, deltaWithCursor, snapshot })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.sync_unavailable");
        }
    }
}
