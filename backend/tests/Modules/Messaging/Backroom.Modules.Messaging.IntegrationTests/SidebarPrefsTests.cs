using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary><c>PUT .../conversations/{id}/prefs</c> and the prefs of the list (docs/contracts/phase-2.md, "Server details (step 17)").</summary>
[Collection(CellCollection.Name)]
public sealed class SidebarPrefsTests(PostgresDatabase database, KeycloakRealm keycloak) : SidebarTestBase(database, keycloak)
{
    private static string In(TimeSpan span) => (DateTimeOffset.UtcNow + span).ToString("o", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Star_OnAJoinedChannel_IsStoredAnsweredAndInTheListAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        var prefs = await PrefsAsync(organizationId, channelId, Bob, new { starred = true });

        prefs["starred"]!.GetValue<bool>().Should().BeTrue();
        prefs["muted"]!.GetValue<bool>().Should().BeFalse();
        prefs["mutedUntil"].Should().BeNull();
        prefs["hidden"]!.GetValue<bool>().Should().BeFalse();
        prefs["sectionId"].Should().BeNull();
        using var list = await ListAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]!.AsArray().Single(candidate => candidate!["id"]!.GetValue<Guid>() == channelId)!;
        item["prefs"]!["starred"]!.GetValue<bool>().Should().BeTrue();
        (await ListIdsAsync(organizationId, Bob, "?filter=starred")).Should().Equal(channelId);
        (await ListIdsAsync(organizationId, Alice, "?filter=starred")).Should().BeEmpty("the star is Bob's own");
    }

    [Fact]
    public async Task Update_IsPartial_KeepsTheFieldsNotSentAndClearsWithNullAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true, mutedUntil = "forever" });

        var kept = await PrefsAsync(organizationId, channelId, Bob, new { hidden = true });
        var cleared = await PrefsAsync(organizationId, channelId, Bob, new { mutedUntil = (string?)null });

        kept["starred"]!.GetValue<bool>().Should().BeTrue();
        kept["mutedUntil"]!.GetValue<string>().Should().Be("forever");
        kept["muted"]!.GetValue<bool>().Should().BeTrue();
        kept["hidden"]!.GetValue<bool>().Should().BeTrue();
        cleared["muted"]!.GetValue<bool>().Should().BeFalse();
        cleared["mutedUntil"].Should().BeNull();
        cleared["starred"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Update_BackToDefaults_RemovesTheRowAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true });
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2", organizationId, bob)).Should().Equal(1L);

        await PrefsAsync(organizationId, channelId, Bob, new { starred = false });

        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2", organizationId, bob)).Should().Equal(0L);
    }

    [Fact]
    public async Task Hide_LeavesTheConversationOutOfTheDefaultListUntilANewMessageArrivesAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await SendMessageAsync(organizationId, channelId, Alice, "one");

        var hidden = await PrefsAsync(organizationId, channelId, Bob, new { hidden = true });

        hidden["hidden"]!.GetValue<bool>().Should().BeTrue();
        (await QuerySingleAsync(
            "SELECT p.hidden_until_seq = c.last_message_seq FROM messaging.conversation_prefs p JOIN messaging.conversations c ON c.id = p.conversation_id WHERE p.conversation_id = $1", channelId))
            .Should().Equal(true);
        (await ListIdsAsync(organizationId, Bob)).Should().NotContain(channelId);
        (await ListIdsAsync(organizationId, Bob, "?filter=people")).Should().NotContain(channelId);
        (await ListIdsAsync(organizationId, Bob, "?filter=starred")).Should().NotContain(channelId);
        (await ListIdsAsync(organizationId, Alice)).Should().Contain(channelId, "hiding is personal");

        await SendMessageAsync(organizationId, channelId, Alice, "two");

        (await ListIdsAsync(organizationId, Bob)).Should().Contain(channelId);
        using var list = await ListAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]!.AsArray().Single(candidate => candidate!["id"]!.GetValue<Guid>() == channelId)!;
        item["prefs"]!["hidden"]!.GetValue<bool>().Should().BeFalse("a message past the hide point exists");
    }

    [Fact]
    public async Task Hide_TheFilters_StillShowTheHiddenConversationAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { hidden = true, starred = true, mutedUntil = "forever" });

        (await ListIdsAsync(organizationId, Bob)).Should().NotContain(channelId);
        (await ListIdsAsync(organizationId, Bob, "?filter=starred")).Should().Contain(channelId);
        (await ListIdsAsync(organizationId, Bob, "?filter=muted")).Should().Contain(channelId);
        (await ListIdsAsync(organizationId, Bob, "?kind=public_channel&filter=starred")).Should().Contain(channelId);
    }

    [Fact]
    public async Task Unhide_ClearsTheHidePointAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { hidden = true });

        await PrefsAsync(organizationId, channelId, Bob, new { hidden = false });

        (await ListIdsAsync(organizationId, Bob)).Should().Contain(channelId);
    }

    [Fact]
    public async Task Mute_WithATimeInTheFutureWithinAYear_IsInForceAndFiltersAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var until = DateTimeOffset.UtcNow.AddHours(8);

        var prefs = await PrefsAsync(organizationId, channelId, Bob, new { mutedUntil = until.ToString("o", CultureInfo.InvariantCulture) });

        prefs["muted"]!.GetValue<bool>().Should().BeTrue();
        DateTimeOffset.Parse(prefs["mutedUntil"]!.GetValue<string>(), CultureInfo.InvariantCulture).Should().BeCloseTo(until, TimeSpan.FromSeconds(1));
        (await ListIdsAsync(organizationId, Bob, "?filter=muted")).Should().Equal(channelId);
        await PrefsAsync(organizationId, channelId, Bob, new { mutedUntil = In(TimeSpan.FromDays(365)) });
    }

    [Fact]
    public async Task Mute_WithAnExpiredTime_ShowsAsNotMutedAndIsNotInTheMutedFilterAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true, mutedUntil = In(TimeSpan.FromHours(1)) });
        await ExecuteAsync("UPDATE messaging.conversation_prefs SET muted_until = now() - interval '1 minute' WHERE conversation_id = $1", channelId);

        (await ListIdsAsync(organizationId, Bob, "?filter=muted")).Should().BeEmpty();
        using var list = await ListAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]!.AsArray().Single(candidate => candidate!["id"]!.GetValue<Guid>() == channelId)!;
        item["prefs"]!["muted"]!.GetValue<bool>().Should().BeFalse();
        item["prefs"]!["mutedUntil"].Should().BeNull();
    }

    [Theory]
    [InlineData("past", "muted_until")]
    [InlineData("too-far", "muted_until")]
    [InlineData("garbage", "muted_until")]
    [InlineData("number", "muted_until")]
    [InlineData("no-zone", "muted_until")]
    [InlineData("starred-text", "starred")]
    [InlineData("hidden-number", "hidden")]
    [InlineData("section-garbage", "section")]
    [InlineData("section-unknown", "section")]
    [InlineData("section-builtin", "section")]
    [InlineData("array", "body")]
    public async Task Update_WithAnInvalidField_IsRefusedWithTheReasonAndStoresNothingAsync(string scenario, string reason)
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        object body = scenario switch
        {
            "past" => new { mutedUntil = In(TimeSpan.FromMinutes(-5)) },
            "too-far" => new { mutedUntil = In(TimeSpan.FromDays(400)) },
            "garbage" => new { mutedUntil = "tomorrow" },
            "number" => new { mutedUntil = 5 },
            // Two days ahead in every zone of the world: a time without a zone is refused, never read in the server's zone.
            "no-zone" => new { mutedUntil = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) },
            "starred-text" => new { starred = "yes" },
            "hidden-number" => new { hidden = 1 },
            "section-garbage" => new { sectionId = "x" },
            "section-unknown" => new { sectionId = Guid.NewGuid() },
            "section-builtin" => new { sectionId = "channels" },
            _ => new[] { 1 },
        };

        using var response = await PutPrefsAsync(organizationId, channelId, Bob, body);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = await ReadJsonAsync(response);
        problem["code"]!.GetValue<string>().Should().Be(reason == "body" ? "messaging.prefs_invalid" : "messaging.prefs_invalid");
        problem["reason"]!.GetValue<string>().Should().Be(reason);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2", organizationId, bob)).Should().Equal(0L);
    }

    [Fact]
    public async Task Section_OfTheCallersOwn_CanBeSetAndClearedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var section = await CreateSectionAsync(organizationId, Bob, "Project");
        var sectionId = Guid.Parse(section["id"]!.GetValue<string>());

        var set = await PrefsAsync(organizationId, channelId, Bob, new { sectionId });
        var cleared = await PrefsAsync(organizationId, channelId, Bob, new { sectionId = (Guid?)null });

        set["sectionId"]!.GetValue<Guid>().Should().Be(sectionId);
        cleared["sectionId"].Should().BeNull();
    }

    [Fact]
    public async Task Update_OnAPublicChannelTheCallerHasNotJoined_IsTheSameNotFoundAsAnUnknownConversationAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");

        using var notJoined = await PutPrefsAsync(organizationId, channelId, Bob, new { starred = true });
        using var unknown = await PutPrefsAsync(organizationId, Guid.NewGuid(), Bob, new { starred = true });

        notJoined.StatusCode.Should().Be(HttpStatusCode.NotFound);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await ReadJsonAsync(notJoined)).ToJsonString().Should().Be((await ReadJsonAsync(unknown)).ToJsonString());
        (await ErrorCodeAsync(await PutPrefsAsync(organizationId, channelId, Bob, new { starred = true }))).Should().Be("messaging.conversation_not_found");
    }

    [Fact]
    public async Task Update_OnAnArchivedConversation_IsAllowedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/archive", Alice, new { }))
        {
        }

        var prefs = await PrefsAsync(organizationId, channelId, Bob, new { starred = true });

        prefs["starred"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public async Task Leave_DeletesThePersonsPrefsInTheSameStepAndARejoinStartsWithDefaultsAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { starred = true, mutedUntil = "forever" });

        using (var left = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
            left.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2", organizationId, bob)).Should().Equal(0L);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        using var list = await ListAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]!.AsArray().Single(candidate => candidate!["id"]!.GetValue<Guid>() == channelId)!;
        item["prefs"]!["starred"]!.GetValue<bool>().Should().BeFalse();
        item["prefs"]!["muted"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Leave_OfAGroupDmByAnotherMemberRemoval_KeepsTheOthersPrefsAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        var alice = await AccountAsync(Alice);
        var bob = await AccountAsync(Bob);
        var group = await OpenDmAsync(organizationId, Alice, bob, carol);
        await PrefsAsync(organizationId, group, Alice, new { starred = true });
        await PrefsAsync(organizationId, group, Bob, new { starred = true });

        using (var left = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { }))
        {
            left.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2", organizationId, alice)).Should().Equal(1L);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.conversation_prefs WHERE org_id = $1 AND account_id = $2", organizationId, bob)).Should().Equal(0L);
    }

    [Fact]
    public async Task Update_PublishesTheChangeToTheCallersOwnAccountGroupOnlyAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();

        await PrefsAsync(organizationId, channelId, Bob, new { starred = true, mutedUntil = "forever" });

        var change = Publisher.PrefsChanges.Should().ContainSingle().Subject;
        change.AccountId.Should().Be(bob, "the account group is the caller's");
        change.OrgId.Should().Be(organizationId);
        change.ConversationId.Should().Be(channelId);
        change.Epoch.Should().BeNull();
        change.Prefs.Starred.Should().BeTrue();
        change.Prefs.MutedUntil.Should().Be("forever");
        Publisher.PrefsChanges.Should().NotContain(other => other.AccountId == alice);
    }

    [Fact]
    public async Task Update_ThatIsRefused_PublishesNothingAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();

        using (await PutPrefsAsync(organizationId, channelId, Bob, new { mutedUntil = "tomorrow" }))
        {
        }

        Publisher.PrefsChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_SixtyOneTimesAMinute_IsLimitedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        HttpStatusCode last = default;
        for (var count = 0; count < 61; count++)
        {
            using var response = await PutPrefsAsync(organizationId, channelId, Bob, new { starred = count % 2 == 0 });
            last = response.StatusCode;
            if (count < 60)
            {
                last.Should().Be(HttpStatusCode.OK);
            }
            else
            {
                (await ErrorCodeAsync(response)).Should().Be("messaging.rate_limited");
                response.Headers.RetryAfter.Should().NotBeNull();
            }
        }

        last.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task GetMuted_ForTheAccount_AnswersTheMutedConversationsInOneStatementAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{other}/join", Bob, new { }))
        {
        }

        await PrefsAsync(organizationId, channelId, Bob, new { mutedUntil = "forever" });
        await PrefsAsync(organizationId, other, Bob, new { mutedUntil = In(TimeSpan.FromHours(1)) });
        await ExecuteAsync("UPDATE messaging.conversation_prefs SET muted_until = now() - interval '1 minute' WHERE conversation_id = $1", other);
        var third = Guid.NewGuid();

        IReadOnlySet<Guid>? muted = null;
        await InOrganizationAsync(organizationId, async services =>
            muted = await services.GetRequiredService<IConversationPrefs>().GetMutedAsync(organizationId, bob, [channelId, other, third], CancellationToken));

        muted.Should().BeEquivalentTo([channelId], "forever is muted, an expired mute and an unknown conversation are not");
        await InOrganizationAsync(organizationId, async services =>
        {
            var prefs = services.GetRequiredService<IConversationPrefs>();
            (await prefs.GetMutedAsync(organizationId, bob, [], CancellationToken)).Should().BeEmpty();
            var tooMany = Enumerable.Range(0, IConversationPrefs.MaxConversations + 1).Select(_ => Guid.NewGuid()).ToArray();
            await prefs.Invoking(sut => sut.GetMutedAsync(organizationId, bob, tooMany, CancellationToken)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        });
    }

    [Fact]
    public async Task GetMuted_ForAnotherAccount_DoesNotSeeTheMuteAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await PrefsAsync(organizationId, channelId, Bob, new { mutedUntil = "forever" });

        IReadOnlySet<Guid>? muted = null;
        await InOrganizationAsync(organizationId, async services =>
            muted = await services.GetRequiredService<IConversationPrefs>().GetMutedAsync(organizationId, alice, [channelId], CancellationToken));

        muted.Should().BeEmpty();
    }
}
