using System.Globalization;
using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// DMs with <c>Features:ReadState</c> on: the answer of <c>POST .../dms</c> carries the read state and its epoch like a list item, an existing
/// DM's unread count is the caller's own, and the author of a message in a DM sees who has seen it.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class DirectMessageReadStateTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    private static readonly string s_epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    protected override bool DirectMessagesEnabled => true;

    protected override bool ReadStateEnabled => true;

    [Fact]
    public async Task Open_WithTheReadStateOn_CarriesTheCallersReadStateAndEpochAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);

        using var created = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob } });
        var fresh = await ReadJsonAsync(created);
        var id = fresh["id"]!.GetValue<Guid>();
        await SendMessageAsync(organizationId, id, Alice, "one");
        await SendMessageAsync(organizationId, id, Alice, "two");
        using var reopened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Bob, new { accountIds = new[] { alice } });

        created.StatusCode.Should().Be(HttpStatusCode.Created);
        fresh["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(0);
        fresh["readState"]!["lastReadSeq"]!.GetValue<long>().Should().Be(0);
        fresh["epoch"]!.GetValue<string>().Should().Be(s_epoch);
        reopened.StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await ReadJsonAsync(reopened);
        again["readState"]!["unreadCount"]!.GetValue<int>().Should().Be(2, "Bob's own unread messages");
        again["participantAccountIds"]!.AsArray().Should().ContainSingle();
    }

    [Fact]
    public async Task Open_WithTheReadStateOnAndNoConfirmedEpoch_StoresNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var bob = await AccountAsync(Bob);
        CellEpoch.Epoch = null;

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob } });

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await ErrorCodeAsync(response)).Should().Be("cell.epoch_unconfirmed");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1", organizationId)).Should().Equal(0L);
    }

    [Fact]
    [Trait("Category", "Privacy")]
    public async Task Seen_InADmOpenedThroughTheApi_NamesWhoSawItToTheAuthorOnlyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var bob = await AccountAsync(Bob);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob } });
        var id = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        var messageId = (await SendMessageAsync(organizationId, id, Alice, "between us"))["id"]!.GetValue<Guid>();
        using (await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{id}/read-state", Bob, new { epoch = s_epoch, lastReadSeq = 1, version = 0, mode = "auto" }))
        {
        }

        using var author = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Alice);
        using var reader = await GetAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/seen", Bob);

        author.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(author);
        body["accounts"]!.AsArray().Select(account => account!.GetValue<Guid>()).Should().Equal(bob);
        body.AsObject().ContainsKey("count").Should().BeFalse();
        reader.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}
