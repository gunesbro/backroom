using System.Net;
using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>With <c>Features:ScheduledMessages</c> off the endpoints answer 404 before anything else is looked at and stored rows stay; the retention job still erases failed drafts.</summary>
[Collection(CellCollection.Name)]
public sealed class ScheduledFlagTests(PostgresDatabase database, KeycloakRealm keycloak) : ScheduledTestBase(database, keycloak)
{
    protected override bool ScheduledMessagesEnabled => false;

    [Fact]
    public async Task Routes_WithTheFlagOff_AnswerUnavailableAndRowsStayAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, created_at, updated_at)
            VALUES ($1, $2, $3, $4, 'kept', now() + interval '2 days', 'pending', now(), now())
            """,
            organizationId, id, alice, channelId);

        using var list = await ListScheduledAsync(organizationId, Alice);
        using var create = await ScheduleAsync(organizationId, Alice, new { conversationId = channelId, text = "x", sendAt = At(TimeSpan.FromHours(1)) });
        using var get = await GetAsync($"/api/v1/orgs/{organizationId}/scheduled-messages/{id}", Alice);
        using var patch = await PatchScheduledAsync(organizationId, id, Alice, new { text = "y" });
        using var delete = await DeleteScheduledAsync(organizationId, id, Alice);
        using var sendNow = await SendNowScheduledAsync(organizationId, id, Alice);

        foreach (var response in new[] { list, create, get, patch, delete, sendNow })
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ErrorCodeAsync(response)).Should().Be("messaging.scheduled_messages_unavailable");
        }

        (await CountRowsAsync(id)).Should().Be(1);
    }

    [Fact]
    public async Task Retention_WithTheFlagOff_StillErasesFailedDraftsAsync()
    {
        var (organizationId, channelId, alice, _) = await ChannelWithBobAsync();
        var id = Guid.CreateVersion7();
        await ExecuteAsync(
            """
            INSERT INTO messaging.scheduled_messages (org_id, id, account_id, conversation_id, text, send_at, status, failure_code, failed_at, created_at, updated_at)
            VALUES ($1, $2, $3, $4, 'old', now(), 'failed', 'conversation_archived', now() - interval '8 days', now(), now())
            """,
            organizationId, id, alice, channelId);

        (await RetentionAsync()).Should().Be(1);

        (await CountRowsAsync(id)).Should().Be(0);
    }
}
