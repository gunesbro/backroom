using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Saved;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Privacy rules of saved messages and reminders (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"; CLAUDE.md, "Privacy rules"):
/// nobody else ever sees anyone's saved items or reminders, a reminder on a message that became unreadable produces no feed row and no notification, and
/// Owner and Admin get nothing more.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class SavedPrivacyTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    private const string Secret = "Quiet-Saved-Marker";

    protected override bool ReadStateEnabled => true;

    [Fact]
    public async Task Saved_OfAnotherPerson_NeverAppearsInListReadsSyncOrLiveEventsAsync()
    {
        var (organizationId, channelId, aliceId, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, Secret);
        await SaveAsync(organizationId, messageId, Alice, new { remindAt = In(TimeSpan.FromHours(4)) });

        (await SavedIdsAsync(organizationId, Bob)).Should().BeEmpty();
        (await SavedIdsAsync(organizationId, Bob, "?tab=reminders")).Should().BeEmpty();
        (await MessageInListAsync(organizationId, channelId, messageId, Bob))["saved"].Should().BeNull();
        using var around = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?around={messageId}&limit=10", Bob);
        (await ReadJsonAsync(around)).ToJsonString().Should().NotContain("\"saved\"");
        using var sync = await GetAsync($"/api/v1/orgs/{organizationId}/sync", Bob);
        (await ReadJsonAsync(sync)).ToJsonString().Should().NotContain("\"saved\"").And.NotContain("remindAt");
        using var snapshot = await GetAsync($"/api/v1/orgs/{organizationId}/sync/snapshot", Bob);
        (await ReadJsonAsync(snapshot)).ToJsonString().Should().NotContain("\"saved\"").And.NotContain("remindAt");

        // Bob acting on the same message changes only his own rows.
        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromHours(9)) });
        using (await DeleteSavedAsync(organizationId, messageId, Bob))
        {
        }

        (await RowAsync(organizationId, aliceId, messageId)).Should().NotBeNull().And.Match<SavedRow?>(row => row!.RemindAt != null);
        Publisher.SavedChanges.Should().OnlyContain(change => change.AccountId == aliceId || change.AccountId == bobId);
        Publisher.SavedChanges.Where(change => change.AccountId == aliceId).Should().ContainSingle("Bob's changes are announced to Bob's account group only");
        (await SavedIdsAsync(organizationId, Alice)).Should().Equal([messageId]);
    }

    [Fact]
    public async Task Put_PrivateConversationMessageOfWhichTheCallerIsNotAMember_GivesOwnerAndAdminNothingMoreAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "admin");
        var silent = await AddSilentMemberAsync(organizationId);
        var bobId = await AccountAsync(Bob);
        // Alice is the organization's owner and Bob an admin; each has a private channel and a DM with the third person that the other is not in.
        var privateA = await CreatePrivateChannelAsync(organizationId, Alice, "secret-a", silent);
        var dmA = await OpenDmAsync(organizationId, Alice, silent);
        var privateB = await CreatePrivateChannelAsync(organizationId, Bob, "secret-b", silent);
        var dmB = await OpenDmAsync(organizationId, Bob, silent);
        var inA = new[] { await SendIdAsync(organizationId, privateA, Alice, Secret), await SendIdAsync(organizationId, dmA, Alice, Secret) };
        var inB = new[] { await SendIdAsync(organizationId, privateB, Bob, Secret), await SendIdAsync(organizationId, dmB, Bob, Secret) };

        foreach (var (username, hidden) in new[] { (Alice, inB), (Bob, inA) })
        {
            foreach (var id in hidden)
            {
                using var response = await PutSavedAsync(organizationId, id, username);
                response.StatusCode.Should().Be(HttpStatusCode.NotFound, "the organization's owner and its admins read no private conversation they are not in");
                (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
            }
        }

        (await SavedCountAsync(organizationId, bobId)).Should().Be(0);
        (await SavedCountAsync(organizationId, await AccountAsync(Alice))).Should().Be(0);

        // Even a row that is there (a person who lost access) does not list for the person's admin colleagues, and the text never leaves.
        await ExecuteAsync("INSERT INTO messaging.saved_items (org_id, account_id, message_id, created_at) VALUES ($1, $2, $3, now())", organizationId, bobId, inA[0]);
        (await SavedPageAsync(organizationId, Bob)).ToJsonString().Should().NotContain(Secret);
        (await SavedPageAsync(organizationId, Bob, "?tab=reminders")).ToJsonString().Should().NotContain(Secret);
    }

    [Fact]
    public async Task Reminder_OnAMessageThatBecameUnreadable_ProducesNoFeedRowNotificationOrLogOfItsTextAsync()
    {
        var (organizationId, _, _, bobId) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bobId);
        var messageId = await SendIdAsync(organizationId, privateId, Alice, Secret);
        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromMinutes(5)) });
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bobId}", Alice, null))
        {
        }

        await ExecuteAsync("UPDATE messaging.saved_items SET reminded_at = now() WHERE remind_at IS NOT NULL AND reminded_at IS NULL AND org_id <> $1", organizationId);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow.AddMinutes(10));
        var job = new ReminderDueJob(new SavedItemsFeature(true), new ActivityFeed(true), time, new UuidV7IdGenerator(time), NullLogger<ReminderDueJob>.Instance);
        await using (var connection = new NpgsqlConnection(Database.MaintenanceConnectionString))
        {
            await connection.OpenAsync(CancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            (await job.RunBatchAsync(connection, transaction, CancellationToken)).Should().BeGreaterThanOrEqualTo(1);
            await transaction.CommitAsync(CancellationToken);
        }

        await PumpAsync<ReminderDue, ReminderDueFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bobId)).Should().BeEmpty("no row for a reminder on a message the person can no longer read");
        (await ActivityEventsAsync(organizationId)).Should().BeEmpty("nothing reaches Notifications");
        Publisher.Activity.Should().BeEmpty();
        Logs.Entries.Should().NotContain(entry => entry.Contains(Secret, StringComparison.Ordinal));
        (await OutboxPayloadsAsync(organizationId, ReminderDue.EventType)).Should().OnlyContain(payload => !System.Text.Encoding.UTF8.GetString(payload).Contains(Secret, StringComparison.Ordinal));
    }

    private async Task<Guid> OpenDmAsync(Guid organizationId, string username, params Guid[] accountIds)
    {
        using var response = await PostAsync($"/api/v1/orgs/{organizationId}/dms", username, new { accountIds });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response))["id"]!.GetValue<Guid>();
    }
}
