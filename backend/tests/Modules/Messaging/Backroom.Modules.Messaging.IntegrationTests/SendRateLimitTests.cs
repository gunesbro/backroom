using System.Net;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Options;
using Backroom.Modules.Messaging.Presentation;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The send limit of the contract (docs/contracts/phase-2.md, flow 2, "Rate limits"): 20 sends per 10 seconds per account and
/// organization, new messages and thread replies together, <c>429 messaging.rate_limited</c> with <c>Retry-After</c>.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SendRateLimitTests(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    protected override bool ThreadsEnabled => true;

    protected override int? SendsPerWindow => null;

    [Fact]
    public async Task Send_TwentyOneTimesInTenSeconds_IsRateLimitedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        for (var index = 0; index < 20; index++)
        {
            using var allowed = await PostSendAsync(organizationId, channelId, Alice);
            allowed.StatusCode.Should().Be(HttpStatusCode.Created, $"send {index + 1}");
        }

        using var limited = await PostSendAsync(organizationId, channelId, Alice);

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(limited)).Should().Be("messaging.rate_limited");
        limited.Headers.RetryAfter.Should().NotBeNull();
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE conversation_id = $1", channelId)).Should().Equal(20L);
    }

    [Fact]
    public async Task SendAndReply_ShareOneLimit_TheTwentyFirstOfEitherIsRateLimitedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        using var root = await PostSendAsync(organizationId, channelId, Alice);
        var rootId = (await ReadJsonAsync(root))["id"]!.GetValue<Guid>();
        for (var index = 0; index < 19; index++)
        {
            using var reply = await PostReplyAsync(organizationId, channelId, rootId, Alice);
            reply.StatusCode.Should().Be(HttpStatusCode.Created, $"reply {index + 1}");
        }

        using var limitedReply = await PostReplyAsync(organizationId, channelId, rootId, Alice);
        using var limitedSend = await PostSendAsync(organizationId, channelId, Alice);

        limitedReply.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await ErrorCodeAsync(limitedReply)).Should().Be("messaging.rate_limited");
        limitedSend.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "sends and replies share one limit");
    }

    [Fact]
    public async Task Send_WhenAnotherAccountOrOrganizationIsLimited_IsNotAffectedAsync()
    {
        var (organizationId, channelId) = await ChannelAsync();
        await AddMemberAsync(organizationId, Bob, role: null);
        using (var join = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
            join.EnsureSuccessStatusCode();
        }

        for (var index = 0; index < 20; index++)
        {
            using var allowed = await PostSendAsync(organizationId, channelId, Alice);
            allowed.EnsureSuccessStatusCode();
        }

        var (otherOrganizationId, otherChannelId) = await ChannelAsync();
        using var bob = await PostSendAsync(organizationId, channelId, Bob);
        using var aliceElsewhere = await PostSendAsync(otherOrganizationId, otherChannelId, Alice);

        bob.StatusCode.Should().Be(HttpStatusCode.Created, "the limit is per account");
        aliceElsewhere.StatusCode.Should().Be(HttpStatusCode.Created, "the limit is per organization");
    }

    [Theory]
    [InlineData("Production", 21)]
    [InlineData("Staging", 21)]
    [InlineData("Production", 0)]
    [InlineData("Development", 10_001)]
    public async Task Start_WithASendLimitOutsideItsRange_FailsAsync(string environment, int sendsPerWindow)
    {
        await using var app = BuildHost(environment, sendsPerWindow);

        var start = async () => await app.StartAsync(CancellationToken);

        await start.Should().ThrowAsync<OptionsValidationException>();
    }

    [Theory]
    [InlineData("Production", 20)]
    [InlineData("Development", 10_000)]
    public async Task Start_WithASendLimitInItsRange_StartsAsync(string environment, int sendsPerWindow)
    {
        await using var app = BuildHost(environment, sendsPerWindow);

        await app.StartAsync(CancellationToken);
        await app.StopAsync(CancellationToken);
    }

    private static WebApplication BuildHost(string environment, int sendsPerWindow)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        builder.Configuration["Messaging:RateLimits:SendsPerWindow"] = sendsPerWindow.ToString(System.Globalization.CultureInfo.InvariantCulture);
        builder.Services.AddMessagingEndpoints();
        return builder.Build();
    }

    private async Task<(Guid OrganizationId, Guid ChannelId)> ChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        return (organizationId, await CreateChannelAsync(organizationId, Alice, "General"));
    }

    private Task<HttpResponseMessage> PostSendAsync(Guid organizationId, Guid channelId, string username) =>
        PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages", username, new { clientMessageId = Guid.NewGuid(), text = "hello" });

    private Task<HttpResponseMessage> PostReplyAsync(Guid organizationId, Guid channelId, Guid rootId, string username) =>
        PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{rootId}/replies",
            username,
            new { clientMessageId = Guid.NewGuid(), text = "reply" });
}
