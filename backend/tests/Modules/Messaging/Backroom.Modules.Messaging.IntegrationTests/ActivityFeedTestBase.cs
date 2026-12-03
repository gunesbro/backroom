using AwesomeAssertions;
using System.Net;
using System.Text.Json.Nodes;
using Npgsql;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Domain.Events;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:ActivityFeed</c> on (docs/contracts/phase-2.md, "Server details (step 13)"). Changes go through the API; the
/// outbox events they write are then delivered to the feed writer's handlers the way the consumer host does (one unit of work, inbox first).
/// </summary>
public abstract class ActivityFeedTestBase(PostgresDatabase database, KeycloakRealm keycloak) : MessagingTestBase(database, keycloak)
{
    protected override bool ActivityFeedEnabled => true;

    protected override bool RichTextEnabled => true;

    protected override bool ThreadsEnabled => true;

    protected override bool DirectMessagesEnabled => true;

    protected override bool MessageEditEnabled => true;

    protected override bool MessageReplyEnabled => true;

    protected record FeedRow(long Seq, string Kind, Guid? ConversationId, Guid? MessageId, Guid ActorAccountId);

    protected static string MentionBlocks(string text, params Guid[] mentioned) =>
        "[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"" + text + " \"}"
        + string.Concat(mentioned.Select(account => ",{\"type\":\"mention\",\"accountId\":\"" + account + "\"}"))
        + "]}]";

    protected async Task<(Guid OrganizationId, Guid ChannelId, Guid AliceId, Guid BobId)> ChannelWithBobAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        await AddMemberAsync(organizationId, Bob, "member");
        var channelId = await CreateChannelAsync(organizationId, Alice, "General");
        using (await PostAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/join", Bob, new { }))
        {
        }

        return (organizationId, channelId, await AccountAsync(Alice), await AccountAsync(Bob));
    }

    protected async Task<JsonNode> SendBlocksAsync(
        Guid organizationId, Guid conversationId, string username, string blocks, Guid? replyTo = null)
    {
        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages",
            username,
            new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(blocks), replyToMessageId = replyTo });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadJsonAsync(response);
    }

    protected async Task<JsonNode> ReplyInThreadAsync(Guid organizationId, Guid conversationId, Guid rootId, string username, string blocks)
    {
        using var response = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages/{rootId}/replies",
            username,
            new { clientMessageId = Guid.NewGuid(), blocks = JsonNode.Parse(blocks) });
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        return await ReadJsonAsync(response);
    }

    /// <summary>Delivers every outbox event of the type to the handler, in order. Returns how many ran (a repeat of one is skipped).</summary>
    internal async Task<int> PumpAsync<TEvent, THandler>(Guid organizationId)
        where TEvent : class, IIntegrationEvent
        where THandler : class, IIntegrationEventHandler<TEvent>
    {
        var ran = 0;
        foreach (var payload in await OutboxPayloadsAsync(organizationId, TEvent.EventType))
        {
            var integrationEvent = IntegrationEventSerializer.Deserialize<TEvent>(payload) ?? throw new InvalidOperationException("The outbox row is not an event.");
            if (await DeliverAsync<TEvent, THandler>(integrationEvent))
            {
                ran++;
            }
        }

        return ran;
    }

    protected async Task<IReadOnlyList<byte[]>> OutboxPayloadsAsync(Guid organizationId, string eventType)
    {
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT payload FROM messaging.outbox WHERE org_id = $1 AND event_type = $2 ORDER BY id", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = eventType });
        var payloads = new List<byte[]>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            payloads.Add(reader.GetFieldValue<byte[]>(0));
        }

        return payloads;
    }

    protected async Task<IReadOnlyList<FeedRow>> FeedAsync(Guid organizationId, Guid accountId)
    {
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT seq, kind, conversation_id, message_id, actor_account_id FROM messaging.activity WHERE org_id = $1 AND account_id = $2 ORDER BY seq", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        var rows = new List<FeedRow>();
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        while (await reader.ReadAsync(CancellationToken))
        {
            rows.Add(new FeedRow(
                reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetGuid(4)));
        }

        return rows;
    }

    protected async Task<int> PendingCountAsync(Guid organizationId) =>
        (int)(long)(await QuerySingleAsync("SELECT count(*) FROM messaging.feed_pending WHERE org_id = $1", organizationId))[0]!;

    protected async Task<IReadOnlyList<JsonNode>> ActivityEventsAsync(Guid organizationId) =>
        [.. (await OutboxAsync(organizationId)).Where(entry => entry.Type == "messaging.activity-added.v1").Select(entry => entry.Payload)];

    protected static string[] Kinds(IEnumerable<FeedRow> rows) => [.. rows.Select(row => row.Kind)];

    protected Task<HttpResponseMessage> RequestAsync(HttpMethod method, string path, string username, object? body = null) =>
        SendAsync(method, path, username, body);
}
