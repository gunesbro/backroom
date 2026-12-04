using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:Forwarding</c> on and every flag a message can meet (docs/contracts/phase-2.md, "Server details (step 16)"). Alice owns the
/// organization, Bob is a member; changes go through the API, and the outbox events the worker would consume are delivered to its handlers by the tests.
/// </summary>
public abstract class ForwardingTestBase(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    protected override bool ForwardingEnabled => true;

    protected override bool MessageReactionsEnabled => true;

    protected override bool MessagePinsEnabled => true;

    protected override bool ReadStateEnabled => true;

    protected static object NoteBlocks(string text) => JsonNode.Parse("[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"" + text + "\"}]}]")!;

    protected Task<HttpResponseMessage> ForwardAsync(Guid organizationId, Guid messageId, string username, object[] targets, object? note = null, Guid? requestId = null) =>
        PostAsync($"/api/v1/orgs/{organizationId}/messages/{messageId}/forward", username, new { targets, note, clientRequestId = requestId ?? Guid.NewGuid() });

    /// <summary>Forwards to the conversations and returns the copies' message ids by conversation.</summary>
    protected async Task<Dictionary<Guid, Guid>> ForwardToAsync(Guid organizationId, Guid messageId, string username, params Guid[] conversationIds)
    {
        using var response = await ForwardAsync(organizationId, messageId, username, [.. conversationIds.Select(id => (object)new { conversationId = id })]);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await ReadJsonAsync(response))["copies"]!.AsArray().ToDictionary(copy => copy!["conversationId"]!.GetValue<Guid>(), copy => copy!["messageId"]!.GetValue<Guid>());
    }

    protected async Task<JsonArray> HistoryAsync(Guid organizationId, Guid conversationId, string username, string query = "")
    {
        // A cursor read names the epoch it belongs to (Phase 2 step 15).
        if (query.Contains("changed_after", StringComparison.Ordinal) || query.Contains("before=", StringComparison.Ordinal) || query.Contains("after=", StringComparison.Ordinal))
        {
            query += $"&epoch={TestCellEpoch.Initial.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }

        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages{query}", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadJsonAsync(response))["items"]!.AsArray();
    }

    protected async Task<JsonNode> MessageAsync(Guid organizationId, Guid conversationId, Guid messageId, string username) =>
        (await HistoryAsync(organizationId, conversationId, username)).Single(item => item!["id"]!.GetValue<Guid>() == messageId)!;

    /// <summary>The body of an error answer without its trace id, to compare two answers.</summary>
    protected static async Task<string> ProblemAsync(HttpResponseMessage response)
    {
        var body = (await ReadJsonAsync(response)).AsObject();
        body.Remove("traceId");
        return $"{(int)response.StatusCode} {body.ToJsonString()}";
    }

    protected async Task<(Guid OrganizationId, Guid General, Guid Other, Guid Alice, Guid Bob)> TwoChannelsAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var general = await CreateChannelAsync(organizationId, Alice, "General");
        var other = await CreateChannelAsync(organizationId, Alice, "Other");
        foreach (var channel in new[] { general, other })
        {
            using var joined = await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channel}/join", Bob, new { });
            joined.EnsureSuccessStatusCode();
        }

        return (organizationId, general, other, await AccountAsync(Alice), await AccountAsync(Bob));
    }

    /// <summary>Stores <paramref name="count"/> copies of the original in the conversation without the API (numbers from 1000 on), to fill an original up to its cap.</summary>
    protected async Task SeedCopiesAsync(Guid organizationId, Guid conversationId, Guid author, Guid originalId, int count)
    {
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, forward_of_message_id)
            SELECT gen_random_uuid(), $1, $2, 1000 + g, 1000 + g, $3, gen_random_uuid(), now(), $4 FROM generate_series(1, $5::int) AS g
            """,
            organizationId, conversationId, author, originalId, count);
        await ExecuteAsync(
            "UPDATE messaging.conversations SET change_seq = GREATEST(change_seq, 1000 + $2::int), last_message_seq = GREATEST(last_message_seq, 1000 + $2::int) WHERE org_id = $1 AND id = $3",
            organizationId, count, conversationId);
    }

    protected async Task<long> CopyCountAsync(Guid organizationId) =>
        (long)(await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE org_id = $1 AND forward_of_message_id IS NOT NULL", organizationId))[0]!;
}
