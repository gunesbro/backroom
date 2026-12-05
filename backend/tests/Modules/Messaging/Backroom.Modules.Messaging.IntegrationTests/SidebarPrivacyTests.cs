using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Privacy rules of the sidebar (docs/contracts/phase-2.md, "Server details (step 17)"; CLAUDE.md, "Privacy rules"): prefs and sections are
/// personal, reachable by no one else through any endpoint, list, sync or live path, and no role changes that.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class SidebarPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    private const string SectionName = "Quiet-Plans-Marker";

    [Fact]
    public async Task Prefs_OfAnotherPerson_NeverAppearInListSyncOrSectionsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var section = await CreateSectionAsync(organizationId, Alice, SectionName);
        await PrefsAsync(organizationId, channelId, Alice, new { starred = true, mutedUntil = "forever", hidden = true, sectionId = section["id"]!.GetValue<string>() });

        using var list = await ListAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]![0]!;
        item["prefs"]!["starred"]!.GetValue<bool>().Should().BeFalse();
        item["prefs"]!["muted"]!.GetValue<bool>().Should().BeFalse();
        item["prefs"]!["hidden"]!.GetValue<bool>().Should().BeFalse();
        (await OkAsync(SyncAsync(organizationId, Bob)))["conversations"]![0]!["prefs"]!["starred"]!.GetValue<bool>().Should().BeFalse();
        (await OkAsync(SnapshotAsync(organizationId, Bob))).ToJsonString().Should().NotContain(SectionName);
        (await SectionIdsAsync(organizationId, Bob)).Should().NotContain(section["id"]!.GetValue<string>());
        (await ListIdsAsync(organizationId, Bob, "?filter=starred")).Should().BeEmpty();
    }

    [Fact]
    public async Task List_PreviewOfAConversationTheCallerIsNotIn_NeverAppearsAsync()
    {
        const string SecretA = "Secret-Preview-Marker-A";
        const string SecretB = "Secret-Preview-Marker-B";
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        // Alice is the organization's owner and Bob an admin; each has a private channel and a DM with Carol that the other is not in.
        var privateA = await CreatePrivateChannelAsync(organizationId, Alice, "secret-a", carol);
        var dmA = await OpenDmAsync(organizationId, Alice, carol);
        var privateB = await CreatePrivateChannelAsync(organizationId, Bob, "secret-b", carol);
        var dmB = await OpenDmAsync(organizationId, Bob, carol);
        await SendMessageAsync(organizationId, privateA, Alice, SecretA);
        await SendMessageAsync(organizationId, dmA, Alice, SecretA);
        await SendMessageAsync(organizationId, privateB, Bob, SecretB);
        await SendMessageAsync(organizationId, dmB, Bob, SecretB);

        // An owner or admin outside a conversation gets no more than any other non-member: no row, no preview text, no id.
        foreach (var (username, secret, hidden) in new[] { (Alice, SecretB, new[] { privateB, dmB }), (Bob, SecretA, new[] { privateA, dmA }) })
        {
            foreach (var query in new[] { string.Empty, "?archived=true", "?kind=direct", "?kind=private_channel", "?filter=people", "?q=carol" })
            {
                using var response = await ListAsync(organizationId, username, query);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                var text = (await ReadJsonAsync(response)).ToJsonString();
                text.Should().NotContain(secret);
                foreach (var id in hidden)
                {
                    text.Should().NotContain(id.ToString());
                }
            }
        }

        // The members themselves do see their own preview.
        using var own = await ListAsync(organizationId, Alice, "?kind=direct");
        (await ReadJsonAsync(own))["items"]![0]!["preview"]!["text"]!.GetValue<string>().Should().Be(SecretA);
    }

    [Fact]
    public async Task List_PreviewAfterLeaving_IsGoneWithTheConversationAsync()
    {
        const string Secret = "Left-Behind-Marker";
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", await AccountAsync(Bob));
        await SendMessageAsync(organizationId, privateId, Alice, Secret);
        using (var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{privateId}/leave", Bob, new { }))
        {
            leave.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        foreach (var query in new[] { string.Empty, "?archived=true" })
        {
            using var response = await ListAsync(organizationId, Bob, query);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await ReadJsonAsync(response)).ToJsonString().Should().NotContain(Secret);
        }
    }

    [Fact]
    public async Task Sections_OfAnotherPerson_AnswerNotFoundOnPatchAndDeleteAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var sectionId = (await CreateSectionAsync(organizationId, Alice, SectionName))["id"]!.GetValue<string>();

        using var patch = await PatchSectionAsync(organizationId, sectionId, Bob, new { name = "mine now" });
        using var delete = await DeleteSectionAsync(organizationId, sectionId, Bob);

        patch.StatusCode.Should().Be(HttpStatusCode.NotFound);
        delete.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await SectionIdsAsync(organizationId, Alice)).Should().Contain(sectionId);
    }

    [Fact]
    public async Task Prefs_ASectionOfAnotherPerson_IsRejectedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var sectionId = (await CreateSectionAsync(organizationId, Alice, SectionName))["id"]!.GetValue<string>();

        using var response = await PutPrefsAsync(organizationId, channelId, Bob, new { sectionId });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("section");
    }

    [Fact]
    public async Task Prefs_OwnerOrAdminOutsideAPrivateChannel_CannotSetThemAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        var privateId = await CreatePrivateChannelAsync(organizationId, Bob, "secret", carol);

        using var response = await PutPrefsAsync(organizationId, privateId, Alice, new { starred = true });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadJsonAsync(response))["code"]!.GetValue<string>().Should().Be("messaging.conversation_not_found");
    }

    [Fact]
    public async Task Search_Q_NeverMatchesPeopleInConversationsTheCallerIsNotInAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var carol = await AddNamedMemberAsync(organizationId, "Zeynep Hidden");
        var dave = await AddNamedMemberAsync(organizationId, "Dave");
        await OpenDmAsync(organizationId, Bob, carol);
        await OpenDmAsync(organizationId, Bob, dave, carol);

        (await ListIdsAsync(organizationId, Alice, "?q=zeynep")).Should().BeEmpty("Alice is in none of those conversations");
        (await ListIdsAsync(organizationId, Bob, "?q=zeynep")).Should().HaveCount(2);
        bob.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Prefs_AfterLeaving_AreGoneAndALeaverSeesNothingAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true });
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        (await QueryCountAsync(organizationId, bob, channelId)).Should().Be(0);
        using var response = await PutPrefsAsync(organizationId, channelId, Bob, new { starred = true });
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Logs_NeverCarrySectionNamesAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var section = await CreateSectionAsync(organizationId, Alice, SectionName);
        using (await PatchSectionAsync(organizationId, section["id"]!.GetValue<string>(), Alice, new { name = SectionName + "-2" }))
        {
        }

        using (await DeleteSectionAsync(organizationId, section["id"]!.GetValue<string>(), Alice))
        {
        }

        Logs.Entries.Should().NotContain(entry => entry.Contains(SectionName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiveEvents_GoOnlyToTheCallersOwnAccountAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();

        await PrefsAsync(organizationId, channelId, Bob, new { starred = true });
        await CreateSectionAsync(organizationId, Bob, "Mine");

        Publisher.PrefsChanges.Should().OnlyContain(change => change.AccountId == bob && change.OrgId == organizationId);
        Publisher.SectionChanges.Should().OnlyContain(change => change.AccountId == bob);
        Publisher.PrefsChanges.Concat<object>(Publisher.SectionChanges).Should().NotBeEmpty();
        alice.Should().NotBeEmpty();
    }

    private async Task<long> QueryCountAsync(Guid organizationId, Guid accountId, Guid conversationId) =>
        (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2 AND conversation_id = $3", organizationId, accountId, conversationId))[0]!;
}
