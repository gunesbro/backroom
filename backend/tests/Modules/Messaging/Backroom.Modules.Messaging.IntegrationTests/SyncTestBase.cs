using System.Globalization;
using System.Text.Json.Nodes;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:ActivityFeed</c> and <c>Features:ReadState</c> on (docs/contracts/phase-2.md, "Server details (step 14)"). Feed rows come
/// from the writer (<see cref="ActivityFeedTestBase.PumpAsync"/>) or are seeded as the writer would have written them (<see cref="SeedFeedAsync"/>).
/// </summary>
public abstract class SyncTestBase(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    protected static readonly string Epoch = TestCellEpoch.Initial.ToString(CultureInfo.InvariantCulture);

    protected override bool ReadStateEnabled => true;

    protected static string CursorOf(long seq, long epoch = TestCellEpoch.Initial) => SyncTokens.EncodeCursor(epoch, seq);

    protected Task<HttpResponseMessage> SyncAsync(Guid organizationId, string? username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/sync{query}", username);

    protected Task<HttpResponseMessage> SnapshotAsync(Guid organizationId, string username, string query = "") =>
        GetAsync($"/api/v1/orgs/{organizationId}/sync/snapshot{query}", username);

    protected static async Task<JsonNode> OkAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        response.EnsureSuccessStatusCode();
        return await ReadJsonAsync(response);
    }

    protected static Guid[] ConversationIds(JsonNode page) =>
        [.. page["conversations"]!.AsArray().Select(item => (item!["conversationId"] ?? item["id"])!.GetValue<Guid>())];

    protected static long[] FeedSeqs(JsonNode page) => [.. page["activity"]!.AsArray().Select(row => row!["feedSeq"]!.GetValue<long>())];

    /// <summary>
    /// Writes <paramref name="count"/> rows to the account's feed the way the writer does (consecutive numbers after the current ones, the cursor
    /// row moved with them). Without a <paramref name="conversationId"/> the rows are <c>invitation_accepted</c>, which name no conversation.
    /// </summary>
    protected async Task SeedFeedAsync(Guid organizationId, Guid accountId, int count, Guid? conversationId = null, string? kind = null, Guid? messageId = null)
    {
        var actor = Guid.NewGuid();
        await ExecuteAsync(
            """
            WITH cur AS (
                INSERT INTO messaging.activity_cursors AS c (org_id, account_id, last_seq) VALUES ($1, $2, $3)
                ON CONFLICT (org_id, account_id) DO UPDATE SET last_seq = c.last_seq + $3
                RETURNING last_seq)
            INSERT INTO messaging.activity (org_id, account_id, seq, kind, conversation_id, message_id, actor_account_id, created_at)
            SELECT $1, $2, cur.last_seq - $3 + n, $4, $5, $6, $7, now()
            FROM cur CROSS JOIN generate_series(1, $3) AS n
            """,
            organizationId, accountId, (long)count, kind ?? (conversationId is null ? "invitation_accepted" : "mention"),
            (object?)conversationId ?? DBNull.Value, (object?)messageId ?? DBNull.Value, actor);
    }

    protected async Task<long> FeedPositionAsync(Guid organizationId, Guid accountId) =>
        (long)(await QuerySingleAsync("SELECT COALESCE(max(last_seq), 0) FROM messaging.activity_cursors WHERE org_id = $1 AND account_id = $2", organizationId, accountId))[0]!;

    protected Task<HttpResponseMessage> PutExplicitReadAsync(Guid organizationId, Guid conversationId, string username, long lastReadSeq) =>
        SendAsync(HttpMethod.Put, $"/api/v1/orgs/{organizationId}/conversations/{conversationId}/read-state", username, new { epoch = Epoch, lastReadSeq, version = (long?)null, mode = "explicit" });
}
