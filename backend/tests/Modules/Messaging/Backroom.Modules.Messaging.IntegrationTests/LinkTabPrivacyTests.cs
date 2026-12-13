using System.Diagnostics;
using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The Links tab and the privacy rules (docs/contracts/phase-2.md, "Privacy rules and their tests"): it answers exactly what the history read allows, never more. A private
/// channel's links reach only its members, another organization's conversation is as unknown as an unknown one, a deleted message, an edited-away address and a message the
/// plan hides are gone, and no address reaches a log or a trace.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class LinkTabPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : LinkTabTestBase(database, keycloak)
{
    private const string Secret = "https://secret-launch.example.test/never-leaks?token=abc123";

    [Fact]
    public async Task List_ForAPrivateChannelTheCallerIsNotIn_AnswersLikeAConversationThatDoesNotExistAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var channelId = await CreatePrivateChannelAsync(organizationId, Alice, "plans");
        await SendLinksAsync(organizationId, channelId, Alice, Secret);
        var unknown = Guid.NewGuid();

        using var refused = await LinksAsync(organizationId, channelId, Bob);
        using var missing = await LinksAsync(organizationId, unknown, Bob);
        using var withCursor = await LinksAsync(organizationId, channelId, Bob, "?limit=0&before=garbage");

        refused.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(refused)).Should().Be("messaging.conversation_not_found");
        var body = await ReadJsonAsync(refused);
        var missingBody = await ReadJsonAsync(missing);
        body.ToJsonString().Should().NotContain("secret-launch").And.NotContain("plans");
        body.AsObject().Remove("traceId");
        missingBody.AsObject().Remove("traceId");
        body.ToJsonString().Replace(channelId.ToString(), "{id}", StringComparison.Ordinal).Should().Be(missingBody.ToJsonString().Replace(unknown.ToString(), "{id}", StringComparison.Ordinal));
        // Whatever the cursor says, an unreadable conversation answers the same (the page size is checked first, as for history).
        withCursor.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var cursorOnly = await LinksAsync(organizationId, channelId, Bob, "?before=garbage");
        cursorOnly.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_AfterTheCallerLeftAPrivateChannel_NoLongerShowsItsLinksAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var bob = await AccountAsync(Bob);
        var channelId = await CreatePrivateChannelAsync(organizationId, Alice, "plans", bob);
        await SendLinksAsync(organizationId, channelId, Alice, Secret);
        (await LinkPageAsync(organizationId, channelId, Bob))["items"]!.AsArray().Should().HaveCount(1);

        using (var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
            leave.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent);
        }

        using var response = await LinksAsync(organizationId, channelId, Bob);
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("secret-launch");
    }

    [Fact]
    public async Task List_AcrossOrganizations_NeverShowsAnotherOrganizationsLinksAsync()
    {
        var first = await ProvisionForAsync(Alice);
        var firstChannel = await CreateChannelAsync(first, Alice, "General");
        await SendLinksAsync(first, firstChannel, Alice, Secret);
        var second = await ProvisionForAsync(Bob);

        // Bob belongs to the second organization only: its conversation id means nothing there, and the first organization's routes refuse him.
        using var inOwnOrganization = await LinksAsync(second, firstChannel, Bob);
        using var inForeignOrganization = await LinksAsync(first, firstChannel, Bob);

        inOwnOrganization.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ErrorCodeAsync(inOwnOrganization)).Should().Be("messaging.conversation_not_found");
        inForeignOrganization.IsSuccessStatusCode.Should().BeFalse();
        (await inForeignOrganization.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("secret-launch");
        using var anonymous = await LinksAsync(first, firstChannel, null);
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task List_DoesNotShowDeletedEditedAwayOrPlanHiddenLinksAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var deleted = await SendLinksAsync(organizationId, channelId, Alice, "https://deleted.example.test/x");
        var edited = await SendLinksAsync(organizationId, channelId, Alice, "https://edited-away.example.test/x");
        var hidden = await SendLinksAsync(organizationId, channelId, Alice, "https://plan-hidden.example.test/x");
        await SendLinksAsync(organizationId, channelId, Alice, "https://visible.example.test/x");
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{deleted}", Alice, null))
        {
        }

        using (await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{edited}", Alice, new { blocks = System.Text.Json.Nodes.JsonNode.Parse(Paragraph("plain now")) }))
        {
        }

        await AgeWithLinksAsync(hidden, TimeSpan.FromDays(30));
        Limits.Set(organizationId, Days);

        var page = await LinkPageAsync(organizationId, channelId, Bob, "?limit=100");

        Urls(page).Should().Equal("https://visible.example.test/x");
        page.ToJsonString().Should().NotContain("deleted.example").And.NotContain("edited-away").And.NotContain("plan-hidden");
    }

    [Fact]
    public async Task List_WithTheLimitLiftedLater_ShowsTheHiddenLinksAgainAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var old = await SendLinksAsync(organizationId, channelId, Alice, "https://old.example.test/");
        await AgeWithLinksAsync(old, TimeSpan.FromDays(30));
        Limits.Set(organizationId, Days);
        Urls(await LinkPageAsync(organizationId, channelId, Bob)).Should().BeEmpty();

        Limits.Set(organizationId, null);

        Urls(await LinkPageAsync(organizationId, channelId, Bob)).Should().Equal("https://old.example.test/");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task List_ForADirectConversationAnOwnerOrAdminIsNotIn_AnswersNotFoundAsync(bool ownerIsOutsider)
    {
        // Alice provisions the organization, so she is its Owner; Bob is an Admin. The one who is not in the conversation is the outsider.
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, SystemRoles.Admin);
        var (creator, outsider) = ownerIsOutsider ? (Bob, Alice) : (Alice, Bob);
        var other = await AddSilentMemberAsync(organizationId);
        using var opened = await PostAsync($"/api/v1/orgs/{organizationId}/dms", creator, new { accountIds = new[] { other } });
        opened.StatusCode.Should().Be(HttpStatusCode.Created);
        var dm = (await ReadJsonAsync(opened))["id"]!.GetValue<Guid>();
        await SendLinksAsync(organizationId, dm, creator, Secret);

        Urls(await LinkPageAsync(organizationId, dm, creator)).Should().Equal([Secret], "a member of the direct conversation sees its links");
        using var refused = await LinksAsync(organizationId, dm, outsider);
        refused.StatusCode.Should().Be(HttpStatusCode.NotFound, "no role, owner included, reads a direct conversation it is not in");
        (await ErrorCodeAsync(refused)).Should().Be("messaging.conversation_not_found");
        (await refused.Content.ReadAsStringAsync(CancellationToken)).Should().NotContain("secret-launch");
    }

    [Fact]
    public async Task List_WhenCalled_LogsAndTracesNoAddressAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await SendLinksAsync(organizationId, channelId, Alice, Secret);
        var tags = new List<string>();
        var traceIds = new HashSet<ActivityTraceId>();
        var requestTraces = new HashSet<ActivityTraceId>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Npgsql" or "Microsoft.AspNetCore",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                lock (tags)
                {
                    tags.AddRange(activity.Tags.Select(tag => tag.Value ?? string.Empty));
                    tags.Add(activity.DisplayName);
                    (activity.Source.Name == "Npgsql" ? traceIds : requestTraces).Add(activity.TraceId);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        var page = await LinkPageAsync(organizationId, channelId, Bob);

        Urls(page).Should().Equal([Secret]);
        lock (tags)
        {
            requestTraces.Should().NotBeEmpty("the request has a trace");
            traceIds.Should().NotBeEmpty().And.BeSubsetOf(requestTraces, "the statements are spans of the request's trace");
            tags.Should().NotContain(tag => tag.Contains("secret-launch", StringComparison.Ordinal) || tag.Contains("abc123", StringComparison.Ordinal));
        }

        Logs.Entries.Should().NotContain(entry => entry.Contains("secret-launch", StringComparison.Ordinal) || entry.Contains("abc123", StringComparison.Ordinal));
        Logs.Entries.Should().Contain(entry => entry.Contains(channelId.ToString(), StringComparison.Ordinal), "the module logs ids");
    }
}

/// <summary>With <c>Features:RichText</c> off (the default) the tab answers like any feature that is not available yet.</summary>
[Collection(CellCollection.Name)]
public sealed class LinkTabFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    [Fact]
    public async Task List_WithRichTextOff_AnswersNotFoundBeforeLookingAtAnythingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");

        foreach (var query in new[] { string.Empty, "?limit=0", "?before=garbage" })
        {
            using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/links{query}", Alice);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.links_unavailable");
        }
    }
}
