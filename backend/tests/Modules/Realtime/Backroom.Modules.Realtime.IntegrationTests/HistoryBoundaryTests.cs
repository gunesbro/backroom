using AwesomeAssertions;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Realtime.Contracts;
using Backroom.Modules.Realtime.Infrastructure.Gateway;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.Valkey;

namespace Backroom.Modules.Realtime.IntegrationTests;

/// <summary>
/// <c>HistoryBoundaryChanged</c> (docs/contracts/phase-2.md, flow 12): when an organization's plan limits change, every client subscribed
/// to the organization hears it, on any node and in no other organization, and the payload names the organization and the computed
/// visible-from moment only (null when unlimited).
/// </summary>
[Collection(CellCollection.Name)]
public sealed class HistoryBoundaryTests(PostgresDatabase database, KeycloakRealm keycloak, ValkeyServer valkey)
    : RealtimeTestBase(database, keycloak, valkey)
{
    [Fact]
    public async Task HistoryBoundaryChanged_PublishedOnNodeA_ReachesTheOrganizationsSubscribersOnNodeBOnlyAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var otherOrganizationId = await ProvisionForAsync(Bob);
        var alice = await ConnectAsync(NodeB, Alice);
        await alice.SubscribeOrganizationAsync(organizationId);
        var bob = await ConnectAsync(NodeB, Bob);
        await bob.SubscribeOrganizationAsync(otherOrganizationId);
        var visibleFrom = DateTimeOffset.UtcNow.AddDays(-14);

        await NodeA.Services.GetRequiredService<ILiveEventPublisher>().PublishAsync(new HistoryBoundaryChangedPayload(organizationId, visibleFrom), CancellationToken);

        var received = await alice.NextHistoryBoundaryAsync();
        received.OrgId.Should().Be(organizationId);
        received.VisibleFrom.Should().BeCloseTo(visibleFrom, TimeSpan.FromMilliseconds(1));
        bob.HasUnreadHistoryBoundary.Should().BeFalse("the event belongs to one organization's group");
    }

    [Fact]
    public async Task Consumer_ForALimitedHistory_PublishesTheComputedVisibleFromAfterTheCommitAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await ConnectAsync(NodeA, Alice);
        await alice.SubscribeOrganizationAsync(organizationId);
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var afterCommit = new AfterCommitActions();
        var consumer = Consumer(now, afterCommit);

        await consumer.HandleAsync(new OrganizationLimitsChangedEvent(Guid.CreateVersion7(), organizationId, now, 14, 1000, 1, true), CancellationToken);
        alice.HasUnreadHistoryBoundary.Should().BeFalse("nothing is sent before the unit of work has committed");
        await afterCommit.RunAsync(CancellationToken);

        var received = await alice.NextHistoryBoundaryAsync();
        received.OrgId.Should().Be(organizationId);
        received.VisibleFrom.Should().Be(now.AddDays(-14));
    }

    [Fact]
    public async Task Consumer_ForAnUnlimitedHistory_PublishesNullAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await ConnectAsync(NodeA, Alice);
        await alice.SubscribeOrganizationAsync(organizationId);
        var afterCommit = new AfterCommitActions();
        var consumer = Consumer(DateTimeOffset.UtcNow, afterCommit);

        await consumer.HandleAsync(new OrganizationLimitsChangedEvent(Guid.CreateVersion7(), organizationId, DateTimeOffset.UtcNow, null, 5, 2, true), CancellationToken);
        await afterCommit.RunAsync(CancellationToken);

        (await alice.NextHistoryBoundaryAsync()).VisibleFrom.Should().BeNull();
    }

    [Fact]
    public async Task Consumer_ForAChangeThatLeavesTheVisibleHistoryAlone_PublishesNothingAsync()
    {
        var organizationId = await ProvisionForAsync(Alice);
        var alice = await ConnectAsync(NodeA, Alice);
        await alice.SubscribeOrganizationAsync(organizationId);
        var afterCommit = new AfterCommitActions();
        var consumer = Consumer(DateTimeOffset.UtcNow, afterCommit);

        await consumer.HandleAsync(new OrganizationLimitsChangedEvent(Guid.CreateVersion7(), organizationId, DateTimeOffset.UtcNow, 14, 5000, 3, false), CancellationToken);
        await afterCommit.RunAsync(CancellationToken);
        await consumer.HandleAsync(new OrganizationLimitsChangedEvent(Guid.CreateVersion7(), organizationId, DateTimeOffset.UtcNow, 14, 5000, 4, true), CancellationToken);
        await afterCommit.RunAsync(CancellationToken);

        (await alice.NextHistoryBoundaryAsync()).VisibleFrom.Should().NotBeNull("the first boundary message to arrive is the one of the change that moved it");
        alice.HasUnreadHistoryBoundary.Should().BeFalse("a quota-only change sent nothing, so the one message is the only one");
    }

    [Fact]
    public void HistoryBoundaryChanged_Serialized_CarriesOnlyTheOrganizationAndTheMoment()
    {
        var payload = new HistoryBoundaryChangedPayload(Guid.NewGuid(), DateTimeOffset.UtcNow);

        var json = MessagePackSerializer.ConvertToJson(MessagePackSerializer.Serialize(payload, cancellationToken: CancellationToken), cancellationToken: CancellationToken);

        json.Should().Contain("\"orgId\"").And.Contain("\"visibleFrom\"");
        System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject().Select(property => property.Key).Should().BeEquivalentTo(["orgId", "visibleFrom"]);
    }

    private OrganizationLimitsChangedConsumer Consumer(DateTimeOffset now, AfterCommitActions afterCommit) =>
        new(NodeA.Services.GetRequiredService<ILiveEventPublisher>(), afterCommit, new FakeTimeProvider(now), NullLogger<OrganizationLimitsChangedConsumer>.Instance);
}
