using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>With <c>Features:Forwarding</c> off the endpoint answers <c>404 forward_unavailable</c> and copies that exist still render.</summary>
[Collection(CellCollection.Name)]
public sealed class ForwardFlagOffTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    protected override bool ForwardingEnabled => false;

    [Fact]
    public async Task Forward_WithTheFlagOff_IsNotFoundForwardUnavailableAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();

        using var response = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }]);

        (response.StatusCode, await ErrorCodeAsync(response)).Should().Be((HttpStatusCode.NotFound, "messaging.forward_unavailable"));
        (await CopyCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Read_OfAnExistingCopyWithTheFlagOff_StillShowsTheForwardAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "still here"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 1);

        var copy = (await HistoryAsync(organizationId, other, Bob)).Single(item => item!["forward"] is not null)!;

        copy["forward"]!["text"]!.GetValue<string>().Should().Be("still here");
        copy["forward"]!["source"]!["name"]!.GetValue<string>().Should().Be("General");
    }
}

/// <summary>Forwarding to people (<c>accountIds</c>) opens a direct message, so it needs <c>Features:DirectMessages</c>.</summary>
[Collection(CellCollection.Name)]
public sealed class ForwardDirectMessagesOffTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    protected override bool DirectMessagesEnabled => false;

    [Fact]
    public async Task Forward_ToAccountIdsWithDirectMessagesOff_IsRefusedAndStoresNothingAsync()
    {
        var (organizationId, general, other, _, bob) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();

        using var response = await ForwardAsync(organizationId, original, Alice, [new { conversationId = other }, new { accountIds = new[] { bob } }]);

        response.IsSuccessStatusCode.Should().BeFalse();
        (await ErrorCodeAsync(response)).Should().Be("messaging.direct_messages_unavailable");
        (await CopyCountAsync(organizationId)).Should().Be(0);
    }
}
