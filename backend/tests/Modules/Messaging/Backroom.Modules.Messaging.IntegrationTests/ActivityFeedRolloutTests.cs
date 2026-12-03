using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Review follow-ups of step 13 (docs/contracts/phase-2.md, "Server details (step 13)"): events that arrive out of order, an app and a
/// worker that disagree about the flag, and the cap on one event's rows.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ActivityFeedRolloutTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    [Fact]
    public async Task MessagePosted_RetriedAfterAnEditGaveAMentionRow_WritesNoSecondRowAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var question = (await SendMessageAsync(organizationId, channelId, Bob, "question"))["id"]!.GetValue<Guid>();
        var answer = await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("answer"), question);
        using var edit = await RequestAsync(
            HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{answer["id"]!.GetValue<Guid>()}", Alice,
            new { blocks = System.Text.Json.Nodes.JsonNode.Parse(MentionBlocks("answer", bob)) });
        edit.StatusCode.Should().Be(HttpStatusCode.OK);

        // The edit's queue is faster than the post's: the retry of the post comes second.
        await PumpAsync<MessageEdited, MessageEditedFeedHandler>(organizationId);
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.Mention);
        (await PendingCountAsync(organizationId)).Should().Be(0);
    }

    [Fact]
    public async Task Writer_ForAnEventTheSendingSideDidNotMarkPending_WritesNothingAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hey", bob));
        // An old event replayed after the flag was off, or sent by an app that has it off: no pending row.
        await ExecuteAsync("DELETE FROM messaging.feed_pending WHERE org_id = $1", organizationId);

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        (await FeedAsync(organizationId, bob)).Should().BeEmpty();
        (await ActivityEventsAsync(organizationId)).Should().BeEmpty();
    }

    [Fact]
    public async Task Writer_ForAnEventTheSendingSideMarkedPending_WritesOnceWhateverTheOrderOfTheRolloutAsync()
    {
        // App on, worker not yet running: the mark waits and no direct event was written.
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        var question = (await SendMessageAsync(organizationId, channelId, Bob, "question"))["id"]!.GetValue<Guid>();
        (await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("answer"), question)).Should().NotBeNull();
        (await PendingCountAsync(organizationId)).Should().Be(1);
        (await ActivityEventsAsync(organizationId)).Should().BeEmpty("the writer, not the send, announces the quoted reply");

        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);

        Kinds(await FeedAsync(organizationId, bob)).Should().Equal(ActivityKinds.QuotedReply);
        (await ActivityEventsAsync(organizationId)).Should().ContainSingle();
    }

    [Fact]
    public async Task Writer_WithMoreRecipientsThanTheCap_KeepsTheMentionAndTheQuotedAuthorFirstAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var mentioned = new Guid("ffffffff-ffff-7fff-bfff-fffffffffffe");
        var quoted = new Guid("ffffffff-ffff-7fff-bfff-ffffffffffff");
        var followers = Enumerable.Range(0, FeedWriter.MaxRecipients + 100).Select(_ => Guid.CreateVersion7()).ToList();
        var entries = followers.Select(account => new FeedEntry(account, ActivityKinds.ThreadReply)).Append(new FeedEntry(quoted, ActivityKinds.QuotedReply)).Append(new FeedEntry(mentioned, ActivityKinds.Mention)).ToList();
        var eventId = Guid.CreateVersion7();

        await using (var scope = Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<OrganizationContext>().Enter(organizationId);
            var session = scope.ServiceProvider.GetRequiredService<DatabaseSession>();
            await session.BeginAsync(CancellationToken);
            await scope.ServiceProvider.GetRequiredService<IFeedStore>().AddPendingAsync(organizationId, eventId, DateTimeOffset.UtcNow, CancellationToken);
            await scope.ServiceProvider.GetRequiredService<FeedWriter>()
                .WriteAsync(organizationId, eventId, entries, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), CancellationToken);
            await session.CommitAsync(CancellationToken);
        }

        (await FeedAsync(organizationId, mentioned)).Should().ContainSingle().Which.Kind.Should().Be(ActivityKinds.Mention);
        (await FeedAsync(organizationId, quoted)).Should().ContainSingle().Which.Kind.Should().Be(ActivityKinds.QuotedReply);
        (await QuerySingleAsync("SELECT count(*) FROM messaging.activity WHERE org_id = $1", organizationId))[0].Should().Be((long)FeedWriter.MaxRecipients);
    }
}
