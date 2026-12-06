using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Modules.Permissions.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Microsoft.Extensions.Time.Testing;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:Polls</c> on (docs/contracts/phase-2.md, flow 4 and "Server details (step 19, polls)"), with the helpers the poll tests share. Edit and
/// delete, threads and forwarding are on too, so the guards a poll must keep can be tested.
/// </summary>
public abstract class PollTestBase(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    /// <summary>
    /// The clock of the cell. The helpers below move it on by two seconds before a change, so a test that makes several changes sees every live event;
    /// the tests of the coalescer move it themselves.
    /// </summary>
    protected FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    protected override TimeProvider? Clock => Time;

    private static readonly TimeSpan s_spacing = TimeSpan.FromSeconds(2);

    protected override bool PollsEnabled => true;

    protected override bool DirectMessagesEnabled => true;

    protected override bool MessageEditEnabled => true;

    protected override bool RichTextEnabled => true;

    protected override bool ThreadsEnabled => true;

    protected override bool ForwardingEnabled => true;

    /// <summary>An organization owned by Alice with a public channel both Alice and Bob have joined.</summary>
    protected async Task<(Guid OrganizationId, Guid ChannelId)> PollChannelAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        await AddMemberAsync(organizationId, Bob, SystemRoles.Member);
        using var join = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { });
        join.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NoContent, HttpStatusCode.Created);
        return (organizationId, channelId);
    }

    protected static object PollBody(
        string question = "Lunch?", string[]? options = null, bool multiple = false, bool anonymous = false, string? resultsVisibility = null, string? closesAt = null, Guid? clientMessageId = null) =>
        new
        {
            clientMessageId = clientMessageId ?? Guid.NewGuid(),
            question,
            options = options ?? ["Pizza", "Sushi", "Salad"],
            multiple,
            anonymous,
            resultsVisibility,
            closesAt,
        };

    protected Task<HttpResponseMessage> PostPollAsync(Guid organizationId, Guid conversationId, string username, object body) =>
        PostAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/polls", username, body);

    /// <summary>Creates a poll and returns its message id.</summary>
    protected async Task<Guid> CreatePollAsync(
        Guid organizationId, Guid conversationId, string username, bool multiple = false, bool anonymous = false, string? resultsVisibility = null, string? closesAt = null, string[]? options = null)
    {
        using var response = await PostPollAsync(organizationId, conversationId, username, PollBody(options: options, multiple: multiple, anonymous: anonymous, resultsVisibility: resultsVisibility, closesAt: closesAt));
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await ReadJsonAsync(response))["message"]!["id"]!.GetValue<Guid>();
    }

    protected Task<HttpResponseMessage> VoteAsync(Guid organizationId, Guid messageId, string username, params int[] optionIds)
    {
        Time.Advance(s_spacing);
        return SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/polls/{messageId}/vote", username, new { optionIds });
    }

    protected Task<HttpResponseMessage> UnvoteAsync(Guid organizationId, Guid messageId, string username)
    {
        Time.Advance(s_spacing);
        return SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/polls/{messageId}/vote", username, null);
    }

    protected Task<HttpResponseMessage> ClosePollAsync(Guid organizationId, Guid messageId, string username)
    {
        Time.Advance(s_spacing);
        return PostAsync($"/api/v1/orgs/{organizationId}/polls/{messageId}/close", username, new { });
    }

    protected Task<HttpResponseMessage> GetPollAsync(Guid organizationId, Guid messageId, string username) =>
        GetAsync($"/api/v1/orgs/{organizationId}/polls/{messageId}", username);

    protected Task<HttpResponseMessage> VotersAsync(Guid organizationId, Guid messageId, int optionId, string username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/polls/{messageId}/options/{optionId}/voters{query}", username);

    protected async Task VoteOkAsync(Guid organizationId, Guid messageId, string username, params int[] optionIds)
    {
        using var response = await VoteAsync(organizationId, messageId, username, optionIds);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    protected async Task<JsonNode> PollAsync(Guid organizationId, Guid messageId, string username)
    {
        using var response = await GetPollAsync(organizationId, messageId, username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await ReadJsonAsync(response);
    }

    protected async Task<long> CountAsync(string table, Guid messageId) =>
        (long)(await QuerySingleAsync($"SELECT count(*) FROM messaging.{table} WHERE message_id = $1", messageId))[0]!;

    /// <summary>The message's <c>version_seq</c>: the number of its latest change.</summary>
    protected async Task<long> VersionAsync(Guid messageId) =>
        (long)(await QuerySingleAsync("SELECT version_seq FROM messaging.messages WHERE id = $1", messageId))[0]!;

    protected static int[] Ids(JsonNode poll, string property) => [.. poll[property]!.AsArray().Select(node => node!.GetValue<int>())];

    protected static int?[] Counts(JsonNode poll) =>
        [.. poll["options"]!.AsArray().Select(option => option!["voteCount"]?.GetValue<int>())];
}
