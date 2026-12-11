using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Organization.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A cell with <c>Features:PlanLimits</c> and the features whose read paths the boundary covers (docs/contracts/phase-2.md, flow 12, "Server details (step 20,
/// history boundary)"). The organization's limits come from <see cref="Limits"/> instead of Organization's cached reader, so a test changes them at once;
/// messages are made old by moving their <c>created_at</c> back (never after a read of the same conversation, which would have cached the boundary).
/// </summary>
public abstract class HistoryBoundaryTestBase(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    protected const int Days = 14;

    protected const string ThumbsUp = "%F0%9F%91%8D";

    protected override bool PlanLimitsEnabled => true;

    protected override bool MessagePinsEnabled => true;

    protected override bool MessageReactionsEnabled => true;

    protected override bool SavedItemsEnabled => true;

    protected override bool PollsEnabled => true;

    protected override bool ForwardingEnabled => true;

    protected override bool SidebarPrefsEnabled => true;

    internal ScriptedPlanLimits Limits { get; } = new();


    protected override void ConfigureCellServices(IServiceCollection services)
    {
        services.AddSingleton(Limits);
        services.Replace(ServiceDescriptor.Scoped<IOrganizationLimits>(provider =>
            new ScriptedPlanLimits.Reader(provider.GetRequiredService<ScriptedPlanLimits>(), provider.GetRequiredService<IOrganizationContext>())));
    }

    protected static string Paragraph(string text) => $$"""[{"type":"paragraph","children":[{"type":"text","text":"{{text}}"}]}]""";

    /// <summary>Moves the message's creation back by <paramref name="age"/>: the way a message becomes older than the plan's window.</summary>
    protected Task AgeAsync(Guid messageId, TimeSpan age) =>
        ExecuteAsync("UPDATE messaging.messages SET created_at = now() - $2 WHERE id = $1", messageId, age);

    protected Task AgeAsync(Guid messageId) => AgeAsync(messageId, TimeSpan.FromDays(30));

    protected async Task<Guid> SendIdAsync(Guid organizationId, Guid conversationId, string username, string text) =>
        (await SendMessageAsync(organizationId, conversationId, username, text))["id"]!.GetValue<Guid>();

    /// <summary>A page of the conversation's messages; the query names the epoch when it carries a cursor.</summary>
    protected async Task<JsonNode> PageAsync(Guid organizationId, Guid conversationId, string username, string query = "")
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{conversationId}/messages{query}", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
        return await ReadJsonAsync(response);
    }

    protected static Guid[] Ids(JsonNode page, string items = "items") =>
        [.. page[items]!.AsArray().Select(item => item!["id"]!.GetValue<Guid>())];

    protected async Task<JsonNode> ConversationInListAsync(Guid organizationId, Guid conversationId, string username)
    {
        using var response = await GetAsync($"/api/v1/orgs/{organizationId}/conversations?limit=100", username);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadJsonAsync(response))["items"]!.AsArray().Single(item => item!["id"]!.GetValue<Guid>() == conversationId)!;
    }

    /// <summary>The status and problem code of an answer: what a caller can tell apart (the trace id differs per request).</summary>
    protected static async Task<string> ProblemAsync(HttpResponseMessage response) =>
        $"{(int)response.StatusCode} {await ErrorCodeAsync(response)}";

    protected static async Task ShouldBeNotFoundAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound, await response.Content.ReadAsStringAsync(CancellationToken));
        (await ErrorCodeAsync(response)).Should().Be(code);
    }
}

/// <summary>Plan limits a test sets per organization; the reader resolves the entered organization like the real one.</summary>
internal sealed class ScriptedPlanLimits
{
    private readonly ConcurrentDictionary<Guid, PlanLimits> _limits = new();

    public void Set(Guid organizationId, int? visibleHistoryDays) => _limits[organizationId] = new PlanLimits(visibleHistoryDays, null);

    internal sealed class Reader(ScriptedPlanLimits script, IOrganizationContext context) : IOrganizationLimits
    {
        public Task<PlanLimits> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(script._limits.GetValueOrDefault(context.OrganizationId ?? throw new InvalidOperationException("No organization entered."), PlanLimits.Unlimited));
    }
}
