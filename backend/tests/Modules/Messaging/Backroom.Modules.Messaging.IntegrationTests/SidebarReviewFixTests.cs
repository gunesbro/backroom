using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Fixes from the independent review of step 17: the participant search in a large organization, Turkish letters and hyphens, races, mute time formats.</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarReviewFixTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    [Fact]
    public async Task Search_Q_InAnOrganizationWithMoreThan200Matches_StillFindsAPartnerWithAHighAccountIdAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await ExecuteAsync(
            """
            INSERT INTO organization.members (org_id, account_id, display_name, email, locale, status, version, joined_at)
            SELECT $1, gen_random_uuid(), 'Match ' || i, 'm' || i || '@example.test', 'en-US', 'active', 1, now() FROM generate_series(1, 250) AS i
            """,
            organizationId);
        var highest = (Guid)(await QuerySingleAsync("SELECT account_id FROM organization.members WHERE org_id = $1 AND display_name LIKE 'Match %' ORDER BY account_id DESC LIMIT 1", organizationId))[0]!;
        var dm = await OpenDmAsync(organizationId, Alice, highest);

        (await ListIdsAsync(organizationId, Alice, "?q=match")).Should().Equal(dm);
    }

    [Fact]
    public async Task Search_Q_FoldsTurkishCapitalsAndSplitsWordsAtHyphensAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var sule = await AddNamedMemberAsync(organizationId, "ŞULE Kaya");
        var anne = await AddNamedMemberAsync(organizationId, "Anne-Marie Dubois");
        var cagri = await AddNamedMemberAsync(organizationId, "ÇAĞRI Öztürk");
        var withSule = await OpenDmAsync(organizationId, Alice, sule);
        var withAnne = await OpenDmAsync(organizationId, Alice, anne);
        var withCagri = await OpenDmAsync(organizationId, Alice, cagri);

        (await ListIdsAsync(organizationId, Alice, "?q=%C5%9F")).Should().Equal(withSule);
        (await ListIdsAsync(organizationId, Alice, "?q=%C5%9Eul")).Should().Equal(withSule);
        (await ListIdsAsync(organizationId, Alice, "?q=mar")).Should().Equal(withAnne);
        (await ListIdsAsync(organizationId, Alice, "?q=anne-m")).Should().Equal(withAnne);
        (await ListIdsAsync(organizationId, Alice, "?q=%C3%A7a%C4%9F")).Should().Equal(withCagri);
        (await ListIdsAsync(organizationId, Alice, "?q=%C3%B6zt")).Should().Equal(withCagri);
    }

    [Theory]
    [InlineData("12/05/2026 10:00")]
    [InlineData("tomorrow")]
    [InlineData("2099-12-05 10:00")]
    [InlineData("2099-12-05T10:00")]
    public async Task Prefs_MutedUntilThatIsNotIso8601WithAZone_ReturnsBadRequestAsync(string text)
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        using var response = await PutPrefsAsync(organizationId, channelId, Bob, new { mutedUntil = text });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(response))["reason"]!.GetValue<string>().Should().Be("muted_until");
    }

    [Fact]
    public async Task Prefs_MutedUntilInIsoWithAnOffset_IsAcceptedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var text = DateTimeOffset.UtcNow.AddDays(2).ToOffset(TimeSpan.FromHours(3)).ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

        var prefs = await PrefsAsync(organizationId, channelId, Bob, new { mutedUntil = text });

        prefs["muted"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Prefs_ASectionDeletedAtTheSameTime_NeverAnswersServerErrorAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        for (var round = 0; round < 8; round++)
        {
            var sectionId = (await CreateSectionAsync(organizationId, Bob, "Race " + round))["id"]!.GetValue<string>();
            var put = PutPrefsAsync(organizationId, channelId, Bob, new { sectionId });
            var delete = DeleteSectionAsync(organizationId, sectionId, Bob);
            using var putResponse = await put;
            using var deleteResponse = await delete;

            putResponse.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
            deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
            (await ListIdsAsync(organizationId, Bob)).Should().Equal(channelId);
            var rows = (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND conversation_id = $2 AND section_id IS NOT NULL", organizationId, channelId))[0]!;
            rows.Should().Be(0, "a deleted section leaves no conversation pointing at it");
        }
    }

    [Fact]
    public async Task Prefs_WrittenWhileTheMembershipCloses_NeverSurviveItAsync()
    {
        for (var round = 0; round < 8; round++)
        {
            var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
            var put = PutPrefsAsync(organizationId, channelId, Bob, new { starred = true });
            var leave = PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { });
            using var putResponse = await put;
            using var leaveResponse = await leave;

            putResponse.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);
            leaveResponse.IsSuccessStatusCode.Should().BeTrue();
            var rows = (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND conversation_id = $2", organizationId, channelId))[0]!;
            rows.Should().Be(0, "the prefs go with the membership, whichever statement ran last");
        }
    }
}
