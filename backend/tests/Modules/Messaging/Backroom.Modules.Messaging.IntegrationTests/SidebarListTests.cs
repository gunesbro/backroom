using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The filters, <c>kind</c> and the participant search <c>q</c> of <c>GET .../conversations</c> (docs/contracts/phase-2.md, "Server details (step 17)").</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarListTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    private async Task<JsonNode> BadAsync(Guid organizationId, string username, string query, string reason)
    {
        using var response = await ListAsync(organizationId, username, query);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        problem["code"]!.GetValue<string>().Should().Be("messaging.filter_invalid");
        problem["reason"]!.GetValue<string>().Should().Be(reason);
        return problem;
    }

    [Fact]
    public async Task Filter_GroupsAndPeople_SplitTheDmsByKindAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        var dave = await AddNamedMemberAsync(organizationId, "Dave");
        var channel = await CreateChannelAsync(organizationId, Alice, "General");
        var pair = await OpenDmAsync(organizationId, Alice, carol);
        var group = await OpenDmAsync(organizationId, Alice, carol, dave);

        (await ListIdsAsync(organizationId, Alice, "?filter=groups")).Should().Equal(group);
        (await ListIdsAsync(organizationId, Alice, "?filter=people")).Should().Equal(pair);
        (await ListIdsAsync(organizationId, Alice, "?kind=public_channel")).Should().Equal(channel);
        (await ListIdsAsync(organizationId, Alice, "?kind=dm")).Should().Equal(pair);
        (await ListIdsAsync(organizationId, Alice, "?kind=group_dm&filter=groups")).Should().Equal(group);
        (await ListIdsAsync(organizationId, Alice, "?kind=public_channel&filter=groups")).Should().BeEmpty();
        (await ListIdsAsync(organizationId, Alice)).Should().BeEquivalentTo([channel, pair, group]);
    }

    [Fact]
    public async Task Filter_Unread_ShowsOnlyConversationsWithUnreadMessagesFromOthersAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var quiet = await CreateChannelAsync(organizationId, Alice, "Quiet");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{quiet}/join", Bob, new { }))
        {
        }

        var own = await CreateChannelAsync(organizationId, Alice, "Own");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{own}/join", Bob, new { }))
        {
        }

        await SendMessageAsync(organizationId, channelId, Alice, "for Bob");
        await SendMessageAsync(organizationId, own, Bob, "Bob's own message");

        (await ListIdsAsync(organizationId, Bob, "?filter=unread")).Should().Equal(channelId);
        (await ListIdsAsync(organizationId, Alice, "?filter=unread")).Should().Equal(own);
    }

    [Fact]
    public async Task Filter_Unread_PagesWithTheKeysetWithoutLosingOrRepeatingRowsAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        var unread = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            var channel = await CreateChannelAsync(organizationId, Alice, $"C{index}");
            using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channel}/join", Bob, new { }))
            {
            }

            if (index % 2 == 0)
            {
                await SendMessageAsync(organizationId, channel, Alice, "hi");
                unread.Add(channel);
            }
        }

        var seen = new List<Guid>();
        string? after = null;
        for (var page = 0; page < 5; page++)
        {
            using var response = await ListAsync(organizationId, Bob, $"?filter=unread&limit=2{(after is null ? string.Empty : "&after=" + after)}");
            var body = await ReadJsonAsync(response);
            seen.AddRange(body["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>()));
            after = body["next"]?.GetValue<string>();
            if (after is null)
            {
                break;
            }
        }

        seen.Should().BeEquivalentTo(unread).And.OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("?filter=nope", "filter")]
    [InlineData("?kind=thread", "kind")]
    [InlineData("?kind=%20", "kind")]
    [InlineData("?q=%20%20", "q")]
    public async Task List_WithAnInvalidParameter_IsRefusedWithTheReasonAsync(string query, string reason)
    {
        var organizationId = await ProvisionForAsync(Alice);

        await BadAsync(organizationId, Alice, query, reason);
    }

    [Fact]
    public async Task Search_WithAQueryOf101Characters_IsRefusedAndOf100IsAcceptedAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);

        await BadAsync(organizationId, Alice, $"?q={new string('a', 101)}", "q");
        (await ListIdsAsync(organizationId, Alice, $"?q={new string('a', 100)}")).Should().BeEmpty();
    }

    [Fact]
    public async Task Search_ByParticipantName_FindsTheDmsAndGroupDmsOfThosePeopleOnlyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var ayse = await AddNamedMemberAsync(organizationId, "Ayşe Yılmaz");
        var veli = await AddNamedMemberAsync(organizationId, "Veli Yılmaz");
        var mert = await AddNamedMemberAsync(organizationId, "Mert Şahin");
        var channel = await CreateChannelAsync(organizationId, Alice, "Ayşe fan club");
        var withAyse = await OpenDmAsync(organizationId, Alice, ayse);
        var withVeli = await OpenDmAsync(organizationId, Alice, veli);
        var group = await OpenDmAsync(organizationId, Alice, ayse, mert);

        (await ListIdsAsync(organizationId, Alice, "?q=ayşe")).Should().BeEquivalentTo([withAyse, group]);
        (await ListIdsAsync(organizationId, Alice, "?q=AYŞE")).Should().BeEquivalentTo([withAyse, group], "case does not matter");
        (await ListIdsAsync(organizationId, Alice, "?q=y%C4%B1lmaz")).Should().BeEquivalentTo([withAyse, withVeli, group], "a prefix of any word of the name");
        (await ListIdsAsync(organizationId, Alice, "?q=ahin")).Should().BeEmpty("a prefix of a word, not a part of it");
        (await ListIdsAsync(organizationId, Alice, "?q=mert&filter=groups")).Should().Equal(group);
        (await ListIdsAsync(organizationId, Alice, "?q=mert&filter=people")).Should().BeEmpty();
        (await ListIdsAsync(organizationId, Alice, "?q=ay%C5%9Fe%20y")).Should().BeEquivalentTo([withAyse, group], "a query of two words matches in a row");
        (await ListIdsAsync(organizationId, Alice, "?q=nobody")).Should().BeEmpty();
        (await ListIdsAsync(organizationId, Alice, "?q=ayşe")).Should().NotContain(channel, "channels have no participants");
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public async Task Search_FoldsTheDotsOfTurkishNamesTheSameInEveryCultureAsync(string culture)
    {
        using var scope = new CultureScope(culture);
        var organizationId = await ProvisionForAsync(Alice);
        var ilker = await AddNamedMemberAsync(organizationId, "İlker Kaya");
        var ilgin = await AddNamedMemberAsync(organizationId, "Ilgın Demir");
        var isik = await AddNamedMemberAsync(organizationId, "ışık İnce");
        var withIlker = await OpenDmAsync(organizationId, Alice, ilker);
        var withIlgin = await OpenDmAsync(organizationId, Alice, ilgin);
        var withIsik = await OpenDmAsync(organizationId, Alice, isik);

        (await ListIdsAsync(organizationId, Alice, "?q=ilk")).Should().Equal(withIlker);
        (await ListIdsAsync(organizationId, Alice, "?q=%C4%B0LK")).Should().Equal(withIlker);
        (await ListIdsAsync(organizationId, Alice, "?q=ILK")).Should().Equal(withIlker);
        (await ListIdsAsync(organizationId, Alice, "?q=%C4%B1lg")).Should().Equal(withIlgin);
        (await ListIdsAsync(organizationId, Alice, "?q=ilg")).Should().Equal(withIlgin);
        (await ListIdsAsync(organizationId, Alice, "?q=ince")).Should().Equal(withIsik);
        (await ListIdsAsync(organizationId, Alice, "?q=%C4%B1%C5%9F")).Should().Equal(withIsik);
        (await ListIdsAsync(organizationId, Alice, "?q=il")).Should().BeEquivalentTo([withIlker, withIlgin]);
    }

    [Fact]
    public async Task Search_WithLikeCharacters_MatchesThemLiterallyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var percent = await AddNamedMemberAsync(organizationId, "50% Off");
        var plain = await AddNamedMemberAsync(organizationId, "Plain Name");
        await OpenDmAsync(organizationId, Alice, percent);
        await OpenDmAsync(organizationId, Alice, plain);

        (await ListIdsAsync(organizationId, Alice, "?q=%25")).Should().BeEmpty("a percent sign is not a wildcard");
        (await ListIdsAsync(organizationId, Alice, "?q=_lain")).Should().BeEmpty("an underscore is not a wildcard");
        (await ListIdsAsync(organizationId, Alice, "?q=50%25")).Should().HaveCount(1);
    }

    [Fact]
    public async Task Search_ForADeactivatedMember_FindsNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var gone = await AddNamedMemberAsync(organizationId, "Gone Person");
        await OpenDmAsync(organizationId, Alice, gone);
        await ExecuteAsync("UPDATE organization.members SET status = 'deactivated' WHERE org_id = $1 AND account_id = $2", organizationId, gone);

        (await ListIdsAsync(organizationId, Alice, "?q=gone")).Should().BeEmpty();
    }

    [Fact]
    public async Task Search_AfterAParticipantLeftAGroup_NoLongerMatchesThemThereAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var carol = await AddNamedMemberAsync(organizationId, "Carol Smith");
        await SetNameAsync(organizationId, bob, "Bob Brown");
        var group = await OpenDmAsync(organizationId, Alice, bob, carol);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { }))
        {
        }

        (await ListIdsAsync(organizationId, Alice, "?q=bob")).Should().BeEmpty();
        (await ListIdsAsync(organizationId, Alice, "?q=carol")).Should().Equal(group);
    }

    [Fact]
    public async Task Search_Pages_WithTheKeysetAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var expected = new List<Guid>();
        for (var index = 0; index < 5; index++)
        {
            var person = await AddNamedMemberAsync(organizationId, $"Sam {index}");
            expected.Add(await OpenDmAsync(organizationId, Alice, person));
        }

        var seen = new List<Guid>();
        string? after = null;
        do
        {
            using var response = await ListAsync(organizationId, Alice, $"?q=sam&limit=2{(after is null ? string.Empty : "&after=" + after)}");
            var body = await ReadJsonAsync(response);
            seen.AddRange(body["items"]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>()));
            after = body["next"]?.GetValue<string>();
        }
        while (after is not null);

        seen.Should().BeEquivalentTo(expected).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task List_WithPrefs_CarriesThemForEveryItemAndTheDefaultsWhenThereIsNoRowAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        using var response = await ListAsync(organizationId, Bob);

        var item = (await ReadJsonAsync(response))["items"]!.AsArray().Single(candidate => candidate!["id"]!.GetValue<Guid>() == channelId)!;
        item["prefs"]!.ToJsonString().Should().Be("""{"starred":false,"muted":false,"mutedUntil":null,"hidden":false,"sectionId":null}""");
    }

    [Fact]
    public async Task List_DoesNotReorderMutedConversationsAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var newer = await CreateChannelAsync(organizationId, Alice, "Newer");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{newer}/join", Bob, new { }))
        {
        }

        await SendMessageAsync(organizationId, channelId, Alice, "old");
        await SendMessageAsync(organizationId, newer, Alice, "new");
        var before = await ListIdsAsync(organizationId, Bob);

        await PrefsAsync(organizationId, newer, Bob, new { mutedUntil = "forever" });

        (await ListIdsAsync(organizationId, Bob)).Should().Equal(before);
    }

    [Fact]
    public async Task List_ArchivedConversations_StayReachableEvenWhenHiddenAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { hidden = true });
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        (await ListIdsAsync(organizationId, Bob, "?archived=true")).Should().Contain(channelId);
    }
}
