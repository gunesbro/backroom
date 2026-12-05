using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The saved list (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"): both tabs, keyset paging, and the access filter that
/// leaves out what the person cannot read now, in the page statement.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedListTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    [Fact]
    public async Task List_SavedTab_IsNewestSavedFirstAndPagesByKeysetAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var ids = new List<Guid>();
        for (var n = 0; n < 5; n++)
        {
            var id = await SendIdAsync(organizationId, channelId, Alice, "m" + n);
            await SaveAsync(organizationId, id, Bob);
            ids.Add(id);
        }

        var first = await SavedPageAsync(organizationId, Bob, "?limit=2");
        var second = await SavedPageAsync(organizationId, Bob, "?limit=2&after=" + Uri.EscapeDataString(first["next"]!.GetValue<string>()));
        var third = await SavedPageAsync(organizationId, Bob, "?limit=2&after=" + Uri.EscapeDataString(second["next"]!.GetValue<string>()));

        IEnumerable<Guid> Ids(System.Text.Json.Nodes.JsonNode page) => page["items"]!.AsArray().Select(item => item!["message"]!["id"]!.GetValue<Guid>());
        Ids(first).Concat(Ids(second)).Concat(Ids(third)).Should().Equal(Enumerable.Reverse(ids));
        third["next"].Should().BeNull();
        first["epoch"]!.GetValue<string>().Should().NotBeNullOrEmpty();
        var item = first["items"]![0]!;
        item["conversationId"]!.GetValue<Guid>().Should().Be(channelId);
        item["savedAt"].Should().NotBeNull();
        item["message"]!["text"]!.GetValue<string>().Should().Be("m4");
        item["message"]!["saved"].Should().NotBeNull();
    }

    [Fact]
    public async Task List_RemindersTab_HoldsOnlyPendingRemindersSoonestFirstAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var late = await SendIdAsync(organizationId, channelId, Alice, "late");
        var soon = await SendIdAsync(organizationId, channelId, Alice, "soon");
        var middle = await SendIdAsync(organizationId, channelId, Alice, "middle");
        var plain = await SendIdAsync(organizationId, channelId, Alice, "plain");
        var fired = await SendIdAsync(organizationId, channelId, Alice, "fired");
        await SaveAsync(organizationId, late, Bob, new { remindAt = In(TimeSpan.FromDays(3)) });
        await SaveAsync(organizationId, soon, Bob, new { remindAt = In(TimeSpan.FromMinutes(20)) });
        await SaveAsync(organizationId, middle, Bob, new { remindAt = In(TimeSpan.FromHours(5)) });
        await SaveAsync(organizationId, plain, Bob);
        await SaveAsync(organizationId, fired, Bob, new { remindAt = In(TimeSpan.FromHours(1)) });
        await ExecuteAsync("UPDATE messaging.saved_items SET reminded_at = now() WHERE account_id = $1 AND message_id = $2", bobId, fired);

        var all = await SavedIdsAsync(organizationId, Bob);
        var reminders = await SavedIdsAsync(organizationId, Bob, "?tab=reminders");
        var firstPage = await SavedPageAsync(organizationId, Bob, "?tab=reminders&limit=2");
        var secondPage = await SavedPageAsync(organizationId, Bob, "?tab=reminders&limit=2&after=" + Uri.EscapeDataString(firstPage["next"]!.GetValue<string>()));

        all.Should().HaveCount(5, "the saved tab holds every saved message, fired reminders included");
        reminders.Should().Equal(soon, middle, late);
        secondPage["items"]!.AsArray().Select(item => item!["message"]!["id"]!.GetValue<Guid>()).Should().Equal(late);
        firstPage["items"]![0]!["remindAt"].Should().NotBeNull();
    }

    [Fact]
    public async Task List_AMessageThePersonCanNoLongerRead_IsLeftOutAndComesBackWithTheMembershipAsync()
    {
        var (organizationId, _, _, bobId) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bobId);
        var secret = await SendIdAsync(organizationId, privateId, Alice, "secret text");
        await SaveAsync(organizationId, secret, Bob, new { remindAt = In(TimeSpan.FromHours(1)) });
        (await SavedIdsAsync(organizationId, Bob)).Should().Equal(secret);

        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bobId}", Alice, null))
        {
        }

        (await SavedIdsAsync(organizationId, Bob)).Should().BeEmpty();
        (await SavedIdsAsync(organizationId, Bob, "?tab=reminders")).Should().BeEmpty();
        (await SavedCountAsync(organizationId, bobId)).Should().Be(1, "the row stays");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{privateId}/members", Alice, new { accountIds = new[] { bobId } }))
        {
        }

        (await SavedIdsAsync(organizationId, Bob)).Should().Equal(secret);
    }

    [Fact]
    public async Task List_AMessageInAPublicChannelThePersonLeft_StaysReadableAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "open");
        await SaveAsync(organizationId, messageId, Bob);
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
        }

        (await SavedIdsAsync(organizationId, Bob)).Should().Equal([messageId], "an open public channel is readable by every member of the organization");
    }

    [Fact]
    public async Task List_WithAnInvalidTabLimitOrCursor_Is400Async()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        using var tab = await ListSavedAsync(organizationId, Bob, "?tab=everything");
        using var limit = await ListSavedAsync(organizationId, Bob, "?limit=0");
        using var tooMany = await ListSavedAsync(organizationId, Bob, "?limit=101");
        using var cursor = await ListSavedAsync(organizationId, Bob, "?after=not-a-cursor");

        tab.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ReadJsonAsync(tab))["reason"]!.GetValue<string>().Should().Be("tab");
        limit.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        tooMany.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        cursor.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorCodeAsync(cursor)).Should().Be("messaging.cursor_invalid");
    }

    [Fact]
    public async Task List_WithoutAConfirmedEpoch_Answers503Async()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        CellEpoch.Epoch = null;
        try
        {
            using var response = await ListSavedAsync(organizationId, Bob);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            CellEpoch.Epoch = TestCellEpoch.Initial;
        }
    }
}
