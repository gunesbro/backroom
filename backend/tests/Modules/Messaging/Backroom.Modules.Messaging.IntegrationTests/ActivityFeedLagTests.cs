using System.Diagnostics;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The performance row "Feed writer and notification lag" (docs/contracts/phase-2.md): p95 1 s from commit to <c>ActivityAdded</c>. A
/// fan-out of several hundred followers is written in a few statements, so the writer's own share is far below the budget.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ActivityFeedLagTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    private const int Followers = 600;

    [Fact]
    public async Task ThreadReply_ToSeveralHundredFollowers_IsWrittenAndAnnouncedWellInsideTheBudgetAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var root = (await SendMessageAsync(organizationId, channelId, Alice, "root"))["id"]!.GetValue<Guid>();
        var first = await ReplyInThreadAsync(organizationId, channelId, root, Alice, MentionBlocks("first"));
        var threadId = first["threadId"]!.GetValue<Guid>();
        await ExecuteAsync(
            """
            WITH m AS (
                INSERT INTO organization.members (org_id, account_id, display_name, email, locale, status, version, joined_at)
                SELECT $1, gen_random_uuid(), 'Follower', n || '@example.test', 'en-US', 'active', 1, now() FROM generate_series(1, $3::int) n
                RETURNING account_id)
            INSERT INTO messaging.thread_followers (org_id, account_id, thread_id, unfollowed, updated_at)
            SELECT $1, account_id, $2, false, now() FROM m
            """,
            organizationId, threadId, Followers);
        await ExecuteAsync("ANALYZE organization.members; ANALYZE messaging.thread_followers; ANALYZE messaging.activity; ANALYZE messaging.activity_cursors");
        var second = await ReplyInThreadAsync(organizationId, channelId, root, Alice, MentionBlocks("second"));
        var secondId = second["message"]!["id"]!.GetValue<Guid>();
        var posted = (await OutboxPayloadsAsync(organizationId, MessagePosted.EventType))
            .Select(payload => Backroom.BuildingBlocks.Infrastructure.Messaging.IntegrationEventSerializer.Deserialize<MessagePosted>(payload)!)
            .Single(candidate => candidate.MessageId == secondId);

        var watch = Stopwatch.StartNew();
        (await DeliverAsync<MessagePosted, MessagePostedFeedHandler>(posted)).Should().BeTrue();
        watch.Stop();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "the contract's p95 from commit to ActivityAdded is 1 s");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.activity WHERE org_id = $1 AND message_id = $2", organizationId, secondId))[0].Should().Be((long)Followers, "the author is not told of their own reply");
        Publisher.Activity.Count(live => live.MessageId == secondId).Should().Be(Followers, "every row is announced live to its person");
        var announced = (await ActivityEventsAsync(organizationId)).Where(entry => entry["message_id"]!.GetValue<Guid>() == secondId).ToList();
        announced.Should().HaveCount(2, "600 accounts go out in events of at most 500");
        announced.Sum(entry => entry["account_ids"]!.AsArray().Count).Should().Be(Followers);
        announced.Max(entry => entry["account_ids"]!.AsArray().Count).Should().BeLessThanOrEqualTo(ActivityAdded.MaxAccounts);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.feed_pending WHERE org_id = $1 AND event_id = $2", organizationId, posted.EventId))[0].Should().Be(0L, "the writer removed the event's mark");
    }
}
