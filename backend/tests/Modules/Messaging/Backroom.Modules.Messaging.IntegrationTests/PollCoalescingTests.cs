using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Polls;
using Backroom.Modules.Realtime.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The fan-out of <c>PollChanged</c> stays bounded (docs/contracts/phase-2.md, "Server details (step 19, polls)"): per poll at most one event per second,
/// the first at once and one trailing event with the latest number, and a bounded map that expires.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class PollCoalescingTests(PostgresDatabase database, KeycloakRealm keycloak) : PollTestBase(database, keycloak)
{
    [Fact]
    public async Task Vote_WhenSeveralChangesFallInOneSecond_AnnouncesTheFirstAtOnceAndOneTrailingEventAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        var created = await VersionAsync(messageId);
        Time.Advance(TimeSpan.FromSeconds(2));

        // The helpers move the clock on; these requests go straight to the endpoint, a few milliseconds apart.
        for (var vote = 1; vote <= 3; vote++)
        {
            using var response = await SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/polls/{messageId}/vote", vote == 2 ? Bob : Alice, new { optionIds = new[] { vote } });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // The first event goes out at once, the others wait for the window to end.
        Publisher.Polls.Select(item => item.VersionSeq).Should().Equal(created + 1);
        (await VersionAsync(messageId)).Should().Be(created + 3);

        Time.Advance(PollChangeCoalescer.Window);
        await WaitForAsync(() => Publisher.Polls.Count == 2);

        // One trailing event carries the latest number.
        Publisher.Polls.Select(item => item.VersionSeq).Should().Equal(created + 1, created + 3);
        Time.Advance(TimeSpan.FromSeconds(5));
        Publisher.Polls.Should().HaveCount(2, "nothing is left to announce");
    }

    [Fact]
    public async Task Vote_WhenTheWindowHasPassed_AnnouncesTheNextChangeAtOnceAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var messageId = await CreatePollAsync(organizationId, channelId, Alice, resultsVisibility: "always");
        var created = await VersionAsync(messageId);

        await VoteOkAsync(organizationId, messageId, Alice, 1);
        await VoteOkAsync(organizationId, messageId, Alice, 2);
        await VoteOkAsync(organizationId, messageId, Alice, 3);

        Publisher.Polls.Select(item => item.VersionSeq).Should().Equal(created + 1, created + 2, created + 3);
    }

    [Fact]
    public async Task Submit_WhenMoreThanTheBoundOfPollsChange_PublishesEveryEventAndKeepsTheMapBoundedAsync()
    {
        var coalescer = new PollChangeCoalescer(Publisher, Time, Microsoft.Extensions.Logging.Abstractions.NullLogger<PollChangeCoalescer>.Instance);
        var organizationId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        var total = PollChangeCoalescer.MaxEntries + 50;

        for (var index = 0; index < total; index++)
        {
            await coalescer.SubmitAsync(new PollChangedPayload(organizationId, conversationId, Guid.NewGuid(), 1, 1, "1"), CancellationToken);
        }

        Publisher.Polls.Should().HaveCount(total, "past the bound an event is published as it comes, never dropped");
        coalescer.Count.Should().BeLessThanOrEqualTo(PollChangeCoalescer.MaxEntries);

        Time.Advance(PollChangeCoalescer.Window * 3);
        await coalescer.SubmitAsync(new PollChangedPayload(organizationId, conversationId, Guid.NewGuid(), 1, 1, "1"), CancellationToken);

        coalescer.Count.Should().Be(1, "the entries of ended windows expire");
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 100 && !condition(); attempt++)
        {
            await Task.Delay(20, CancellationToken);
        }
    }
}
