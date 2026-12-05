using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Scheduled;
using Backroom.Modules.Organization.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// How many drafts a person may keep (pending and failed together) and what happens to drafts when their author loses access (docs/contracts/phase-2.md, "Server
/// details (step 18)"): a closed membership erases the drafts of that conversation in the same statement, a removed organization member loses all of them.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ScheduledDraftsTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    private Task AddFillersAsync(Guid organizationId, Guid account, Guid conversationId, string status, int count) =>
        ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, failure_code, failed_at, created_at, updated_at)
            SELECT $1, gen_random_uuid(), $2, $3, 'filler', now() + interval '10 days', $4, CASE WHEN $4 = 'failed' THEN 'x' END,
                CASE WHEN $4 = 'failed' THEN now() END, now(), now()
            FROM generate_series(1, $5)
            """,
            organizationId, account, conversationId, status, count);

    [Fact]
    public async Task Create_WhenPendingAndFailedDraftsReachTwoHundred_IsRefusedWithFewPendingAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await AddFillersAsync(organizationId, alice, channelId, "failed", 150);
        await AddFillersAsync(organizationId, alice, channelId, "pending", 49);

        using var last = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "200th", sendAt = At(TimeSpan.FromHours(1)) });
        using var over = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "201st", sendAt = At(TimeSpan.FromHours(1)) });

        last.StatusCode.Should().Be(HttpStatusCode.Created);
        over.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(over)).Should().Be("messaging.scheduled_limit");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.scheduled_messages WHERE account_id = $1 AND status = 'pending'", alice))[0].Should().Be(50L);
        ScheduledMessagesFeature.MaxDrafts.Should().Be(200);
    }

    [Fact]
    public async Task Create_WhenFailedDraftsFillTheRestOfTheLimit_StillAllowsTheHundredthPendingOneAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        await AddFillersAsync(organizationId, alice, channelId, "failed", 100);
        await AddFillersAsync(organizationId, alice, channelId, "pending", 99);

        using var last = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "100th pending", sendAt = At(TimeSpan.FromHours(1)) });
        using var over = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "one too many", sendAt = At(TimeSpan.FromHours(1)) });

        last.StatusCode.Should().Be(HttpStatusCode.Created);
        over.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task List_OfAFailedDraft_CarriesWhenItFailedAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var id = (await ScheduledAsync(organizationId, Bob, channelId, "will fail", TimeSpan.FromMinutes(2)))["id"]!.GetValue<Guid>();
        await LoseAccessAsync(id);
        Time.Advance(TimeSpan.FromMinutes(3));
        await RunDueAsync(organizationId);

        using var list = await ListScheduledAsync(organizationId, Bob);
        var item = (await ReadJsonAsync(list))["items"]![0]!;

        item["status"]!.GetValue<string>().Should().Be("failed");
        DateTimeOffset.Parse(item["failedAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).Should().BeCloseTo(Time.GetUtcNow(), TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Leave_OfAChannel_ErasesTheDraftsOfThatConversationOnlyAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "other");
        await AddSecondMemberAsync(organizationId, other);
        var here = (await ScheduledAsync(organizationId, Bob, channelId, "here", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();
        var there = (await ScheduledAsync(organizationId, Bob, other, "there", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();
        var alices = (await ScheduledAsync(organizationId, Alice, channelId, "alice", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();

        using (var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/leave", Bob, new { }))
        {
            leave.EnsureSuccessStatusCode();
        }

        (await CountRowsAsync(here)).Should().Be(0);
        (await CountRowsAsync(there)).Should().Be(1);
        (await CountRowsAsync(alices)).Should().Be(1);
    }

    [Fact]
    public async Task RemoveMember_ErasesTheirDraftsOfThatChannelAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var channelId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bob);
        var id = (await ScheduledAsync(organizationId, Bob, channelId, "gone", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();

        using (var removed = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{channelId}/members/{bob}", Alice, null))
        {
            removed.EnsureSuccessStatusCode();
        }

        (await CountRowsAsync(id)).Should().Be(0);
    }

    [Fact]
    public async Task Leave_OfAGroupDm_ErasesTheirDraftsAsync()
    {
        var (organizationId, _, _, bob) = await ChannelWithBobAsync();
        var carol = await AddNamedMemberAsync(organizationId, "Carol");
        var group = await DmAsync(organizationId, Alice, bob, carol);
        var id = (await ScheduledAsync(organizationId, Bob, group, "dm draft", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();

        using (var leave = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{group}/leave", Bob, new { }))
        {
            leave.EnsureSuccessStatusCode();
        }

        (await CountRowsAsync(id)).Should().Be(0);
    }

    [Fact]
    public async Task MemberRemoved_ErasesEveryDraftOfThePersonInThatOrganizationOnlyAsync()
    {
        var (organizationId, channelId, alice, bob) = await ChannelWithBobAsync();
        var other = await CreateChannelAsync(organizationId, Alice, "other");
        await AddSecondMemberAsync(organizationId, other);
        var first = (await ScheduledAsync(organizationId, Bob, channelId, "a", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();
        var second = (await ScheduledAsync(organizationId, Bob, other, "b", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();
        var alices = (await ScheduledAsync(organizationId, Alice, channelId, "c", TimeSpan.FromHours(2)))["id"]!.GetValue<Guid>();
        _ = alice;

        var ran = await DeliverAsync<MemberRemoved, ScheduledMemberRemovedHandler>(new MemberRemoved(Guid.CreateVersion7(), organizationId, Time.GetUtcNow(), bob, 1));

        ran.Should().BeTrue();
        (await CountRowsAsync(first)).Should().Be(0);
        (await CountRowsAsync(second)).Should().Be(0);
        (await CountRowsAsync(alices)).Should().Be(1);
    }

    private Task AddSecondMemberAsync(Guid organizationId, Guid conversationId) =>
        ExecuteAsync(
            """
            INSERT INTO messaging.conversation_members (org_id, conversation_id, account_id, role, joined_seq, added_by, joined_at)
            SELECT $1, $2, a.account_id, 'member', 0, a.account_id, now() FROM organization.members a WHERE a.org_id = $1
                AND NOT EXISTS (SELECT 1 FROM messaging.conversation_members m WHERE m.conversation_id = $2 AND m.account_id = a.account_id)
            """,
            organizationId, conversationId);
}
