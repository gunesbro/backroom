using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>The sidebar sections API (docs/contracts/phase-2.md, "Server details (step 17)"): personal sections, the two fixed ones and their settings.</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarSectionsTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    private async Task<Guid> OrganizationWithBobAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        return organizationId;
    }

    [Fact]
    public async Task List_WithoutAnyRow_HasTheTwoFixedSectionsWithTheirDefaultsAsync()
    {
        var organizationId = await OrganizationWithBobAsync();

        var items = (await OkAsync(SectionsAsync(organizationId, Bob)))["items"]!.AsArray();

        items.Should().HaveCount(2);
        items[0]!["id"]!.GetValue<string>().Should().Be("channels");
        items[0]!["kind"]!.GetValue<string>().Should().Be("channels");
        items[0]!["name"].Should().BeNull();
        items[0]!["maxItems"].Should().BeNull();
        items[0]!["show"]!.GetValue<string>().Should().Be("all");
        items[0]!["sort"]!.GetValue<string>().Should().Be("recent");
        items[0]!["collapsed"]!.GetValue<bool>().Should().BeFalse();
        items[1]!["id"]!.GetValue<string>().Should().Be("dms");
        items[1]!["maxItems"]!.GetValue<int>().Should().Be(5, "the DMs show five by default");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.sidebar_sections WHERE org_id = $1", organizationId)).Should().Equal(0L);
    }

    [Fact]
    public async Task Create_TrimsTheNameAndPutsTheSectionLastWithADensePositionAsync()
    {
        var organizationId = await OrganizationWithBobAsync();

        var first = await CreateSectionAsync(organizationId, Bob, "  Proje Atlas  ");
        var second = await CreateSectionAsync(organizationId, Bob, "Second");
        var same = await CreateSectionAsync(organizationId, Bob, "Second");

        first["name"]!.GetValue<string>().Should().Be("Proje Atlas");
        first["kind"]!.GetValue<string>().Should().Be("custom");
        first["position"]!.GetValue<double>().Should().Be(2);
        second["position"]!.GetValue<double>().Should().Be(3);
        same["id"]!.GetValue<string>().Should().NotBe(second["id"]!.GetValue<string>(), "names are not unique");
        (await SectionIdsAsync(organizationId, Bob)).Should().Equal("channels", "dms", first["id"]!.GetValue<string>(), second["id"]!.GetValue<string>(), same["id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u0007bell")]
    public async Task Create_WithAnInvalidName_IsRefusedAsync(string name)
    {
        var organizationId = await OrganizationWithBobAsync();

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        problem["code"]!.GetValue<string>().Should().Be("messaging.section_invalid");
        problem["reason"]!.GetValue<string>().Should().Be("name");
    }

    [Fact]
    public async Task Create_WithANameOf81Characters_IsRefusedAndOf80IsAcceptedAsync()
    {
        var organizationId = await OrganizationWithBobAsync();

        using var tooLong = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name = new string('a', 81) });
        var fits = await CreateSectionAsync(organizationId, Bob, new string('a', 80));

        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        fits["name"]!.GetValue<string>().Should().HaveLength(80);
    }

    [Fact]
    public async Task Create_WithoutAName_OrWithABadPosition_IsRefusedAsync()
    {
        var organizationId = await OrganizationWithBobAsync();

        using var noName = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { position = 1 });
        using var nan = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name = "x", position = 2_000_000_000 });
        using var text = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name = "x", position = "first" });

        (await ReadJsonAsync(noName))["reason"]!.GetValue<string>().Should().Be("name");
        (await ReadJsonAsync(nan))["reason"]!.GetValue<string>().Should().Be("position");
        (await ReadJsonAsync(text))["reason"]!.GetValue<string>().Should().Be("position");
    }

    [Fact]
    public async Task Create_AFiftyFirstSection_IsRefusedWithTheLimitAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        for (var index = 0; index < 50; index++)
        {
            await CreateSectionAsync(organizationId, Bob, $"S{index}");
        }

        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name = "one too many" });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(response)).Should().Be("messaging.section_limit");
        (await CreateSectionOkAsync(organizationId, Alice)).Should().NotBeNull("the limit is per person");
    }

    private async Task<JsonNode> CreateSectionOkAsync(Guid organizationId, string username) => await CreateSectionAsync(organizationId, username, "Mine");

    [Fact]
    public async Task Create_AtTheSameTime_NeverPassesTheLimitAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        for (var index = 0; index < 45; index++)
        {
            await CreateSectionAsync(organizationId, Bob, $"S{index}");
        }

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async index =>
        {
            using var response = await PostAsync($"/api/v1/orgs/{organizationId}/sidebar/sections", Bob, new { name = $"R{index}" });
            return response.StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.Created).Should().Be(5);
        responses.Count(status => status == HttpStatusCode.Conflict).Should().Be(5);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.sidebar_sections WHERE org_id = $1 AND kind = 'custom'", organizationId)).Should().Equal(50L);
    }

    [Fact]
    public async Task Update_ChangesTheSettingsPartiallyAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        var section = await CreateSectionAsync(organizationId, Bob, "Old");
        var id = section["id"]!.GetValue<string>();

        var changed = await OkAsync(PatchSectionAsync(organizationId, id, Bob, new { name = "New", collapsed = true, show = "unread", sort = "name", maxItems = 15 }));
        var again = await OkAsync(PatchSectionAsync(organizationId, id, Bob, new { maxItems = (int?)null }));

        changed["name"]!.GetValue<string>().Should().Be("New");
        changed["collapsed"]!.GetValue<bool>().Should().BeTrue();
        changed["show"]!.GetValue<string>().Should().Be("unread");
        changed["sort"]!.GetValue<string>().Should().Be("name");
        changed["maxItems"]!.GetValue<int>().Should().Be(15);
        again["maxItems"].Should().BeNull("null means all");
        again["name"]!.GetValue<string>().Should().Be("New", "a field that was not sent stays");
    }

    [Theory]
    [InlineData("name", "")]
    [InlineData("position", "x")]
    [InlineData("collapsed", "yes")]
    [InlineData("show", "some")]
    [InlineData("sort", "oldest")]
    [InlineData("maxItems", 7)]
    [InlineData("maxItems", "all")]
    public async Task Update_WithAnInvalidValue_IsRefusedWithTheFieldAsync(string field, object value)
    {
        var organizationId = await OrganizationWithBobAsync();
        var id = (await CreateSectionAsync(organizationId, Bob, "S"))["id"]!.GetValue<string>();

        using var response = await PatchSectionAsync(organizationId, id, Bob, new Dictionary<string, object> { [field] = value });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        problem["code"]!.GetValue<string>().Should().Be("messaging.section_invalid");
        problem["reason"]!.GetValue<string>().Should().Be(field == "maxItems" ? "max_items" : field);
    }

    [Fact]
    public async Task Reorder_IsOnePatchWithThePositionBetweenTheNeighborsAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        var a = (await CreateSectionAsync(organizationId, Bob, "A"))["id"]!.GetValue<string>();
        var b = (await CreateSectionAsync(organizationId, Bob, "B"))["id"]!.GetValue<string>();
        var c = (await CreateSectionAsync(organizationId, Bob, "C"))["id"]!.GetValue<string>();

        await OkAsync(PatchSectionAsync(organizationId, c, Bob, new { position = 0.5 }));
        await OkAsync(PatchSectionAsync(organizationId, b, Bob, new { position = 0.25 }));

        (await SectionIdsAsync(organizationId, Bob)).Should().Equal("channels", b, c, "dms", a);
    }

    [Fact]
    public async Task Tie_InPositions_ResolvesByIdAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        var a = (await CreateSectionAsync(organizationId, Bob, "A", position: 10))["id"]!.GetValue<string>();
        var b = (await CreateSectionAsync(organizationId, Bob, "B", position: 10))["id"]!.GetValue<string>();

        var ids = await SectionIdsAsync(organizationId, Bob);

        ids.Skip(2).Should().Equal([.. new[] { a, b }.Order(StringComparer.Ordinal)]);
    }

    [Fact]
    public async Task UpdateOfAFixedSection_CreatesItsRowOnTheFirstChangeAndRefusesANameAsync()
    {
        var organizationId = await OrganizationWithBobAsync();

        var changed = await OkAsync(PatchSectionAsync(organizationId, "dms", Bob, new { collapsed = true, sort = "name" }));
        using var rename = await PatchSectionAsync(organizationId, "channels", Bob, new { name = "Mine" });
        var all = await OkAsync(PatchSectionAsync(organizationId, "dms", Bob, new { maxItems = (int?)null, position = 2.5 }));

        changed["id"]!.GetValue<string>().Should().Be("dms");
        changed["collapsed"]!.GetValue<bool>().Should().BeTrue();
        changed["maxItems"]!.GetValue<int>().Should().Be(5, "the row starts from the defaults");
        rename.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(rename))["reason"]!.GetValue<string>().Should().Be("name");
        all["maxItems"].Should().BeNull();
        all["position"]!.GetValue<double>().Should().Be(2.5);
        all["collapsed"]!.GetValue<bool>().Should().BeTrue("a field that was not sent stays");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.sidebar_sections WHERE org_id = $1 AND kind = 'dms'", organizationId)).Should().Equal(1L);
    }

    [Fact]
    public async Task Delete_OfASection_ClearsTheSectionOfItsConversationsAndLeavesTheOthersAloneAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{other}/join", Bob, new { }))
        {
        }

        var doomed = Guid.Parse((await CreateSectionAsync(organizationId, Bob, "Doomed"))["id"]!.GetValue<string>());
        var kept = Guid.Parse((await CreateSectionAsync(organizationId, Bob, "Kept"))["id"]!.GetValue<string>());
        await PrefsAsync(organizationId, channelId, Bob, new { sectionId = doomed, starred = true });
        await PrefsAsync(organizationId, other, Bob, new { sectionId = kept });
        var third = await CreateChannelAsync(organizationId, Alice, "Third");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{third}/join", Bob, new { }))
        {
        }

        await PrefsAsync(organizationId, third, Bob, new { sectionId = doomed });

        using var response = await DeleteSectionAsync(organizationId, doomed.ToString(), Bob);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await SectionIdsAsync(organizationId, Bob)).Should().NotContain(doomed.ToString()).And.Contain(kept.ToString());
        (await QuerySingleAsync("SELECT section_id IS NULL, starred FROM messaging.conversation_prefs WHERE conversation_id = $1", channelId)).Should().Equal(true, true);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE conversation_id = $1", third)).Should().Equal(0L);
        (await QuerySingleAsync("SELECT section_id FROM messaging.conversation_prefs WHERE conversation_id = $1", other)).Should().Equal(kept);
    }

    [Fact]
    public async Task Delete_OfAFixedSection_OrAnUnknownOne_IsRefusedAsync()
    {
        var organizationId = await OrganizationWithBobAsync();

        using var fixedSection = await DeleteSectionAsync(organizationId, "dms", Bob);
        using var unknown = await DeleteSectionAsync(organizationId, Guid.NewGuid().ToString(), Bob);
        using var garbage = await DeleteSectionAsync(organizationId, "nope", Bob);

        fixedSection.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(fixedSection))["reason"]!.GetValue<string>().Should().Be("builtin");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        garbage.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(unknown)).Should().Be("messaging.section_not_found");
    }

    [Fact]
    public async Task Writes_PublishSectionsChangedToTheCallersAccountGroupOnlyAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        var bob = await AccountAsync(Bob);

        var section = await CreateSectionAsync(organizationId, Bob, "S");
        await OkAsync(PatchSectionAsync(organizationId, section["id"]!.GetValue<string>(), Bob, new { collapsed = true }));
        using (await DeleteSectionAsync(organizationId, section["id"]!.GetValue<string>(), Bob))
        {
        }

        Publisher.SectionChanges.Should().HaveCount(3).And.OnlyContain(change => change.AccountId == bob && change.OrgId == organizationId);
    }

    [Fact]
    public async Task Writes_SixtyOneTimesAMinute_AreLimitedAsync()
    {
        var organizationId = await OrganizationWithBobAsync();
        var id = (await CreateSectionAsync(organizationId, Bob, "S"))["id"]!.GetValue<string>();
        HttpStatusCode last = default;
        for (var count = 1; count < 61; count++)
        {
            using var response = await PatchSectionAsync(organizationId, id, Bob, new { collapsed = count % 2 == 0 });
            last = response.StatusCode;
        }

        last.Should().Be(HttpStatusCode.TooManyRequests, "the create counted as the first of 60");
    }
}
