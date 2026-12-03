using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>Features:DirectMessages</c> off (the default): opening a DM and converting a group DM answer <c>404 messaging.direct_messages_unavailable</c>
/// and change nothing; reads carry no <c>participantAccountIds</c>. Stored DMs stay readable.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class DirectMessageFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    [Fact]
    public async Task DirectMessageRoutes_WithTheFlagOff_AreUnavailableAndChangeNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await SeedDirectAsync(organizationId, "group_dm", alice, bob, carol);

        using var open = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { bob } });
        using var invalid = await PostAsync($"/api/v1/orgs/{organizationId}/dms", Alice, new { accountIds = new[] { alice } });
        using var convert = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/convert-to-private-channel", Alice, new { name = "Mine" });
        using var convertUnknown = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{Guid.CreateVersion7()}/convert-to-private-channel", Alice, new { name = "Mine" });

        foreach (var response in new[] { open, invalid, convert, convertUnknown })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.direct_messages_unavailable");
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversations WHERE org_id = $1", organizationId)).Should().Equal(1L);
        (await QuerySingleAsync("SELECT kind, name IS NULL FROM messaging.conversations WHERE id = $1", group)).Should().Equal("group_dm", true);
        (await OutboxAsync(organizationId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Reads_OfAStoredGroupDm_WithTheFlagOff_CarryNoParticipantsAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var carol = await AddSilentMemberAsync(organizationId);
        var group = await SeedDirectAsync(organizationId, "group_dm", alice, bob, carol);
        var dm = await SeedDirectAsync(organizationId, "dm", alice, bob);

        using var list = await GetAsync($"/api/v1/orgs/{organizationId}/conversations", Alice);
        using var archived = await GetAsync($"/api/v1/orgs/{organizationId}/conversations?archived=true", Alice);
        using var detail = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{group}", Alice);

        var listed = await list.Content.ReadAsStringAsync(CancellationToken);
        listed.Should().Contain(group.ToString()).And.Contain(dm.ToString()).And.NotContain("participantAccountIds");
        (await archived.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("participantAccountIds");
        (await detail.Content.ReadAsStringAsync(CancellationToken)).Should().Contain("group_dm").And.NotContain("participantAccountIds");
    }

    private async Task<Guid> SeedDirectAsync(Guid organizationId, string kind, params Guid[] participants)
    {
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            "INSERT INTO messaging.conversations (id, org_id, kind, created_by, created_at, member_count) VALUES ($1, $2, $3, $4, now(), $5)",
            id, organizationId, kind, participants[0], participants.Length);
        foreach (var participant in participants)
        {
            await ExecuteAsync(
                "INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_at, joined_seq, added_by) VALUES ($1, $2, $3, 'member', now(), 0, $3)",
                organizationId, id, participant);
        }

        return id;
    }
}
