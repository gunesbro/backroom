using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Application.Sync;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// <c>pending</c> and <c>degraded</c> (docs/adr/0011, "Pending events" and "Stuck events"): a <c>feed_pending</c> row created before the request began
/// sets <c>pending</c> for five minutes, then <c>degraded</c>. The clock is the cell's <see cref="TimeProvider"/>.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SyncPendingTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    protected override TimeProvider? Clock => _time;

    [Fact]
    public async Task Flags_WithoutPendingRows_AreBothFalseAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();

        (await FlagsAsync(organizationId)).Should().Be((false, false));
    }

    [Theory]
    [InlineData(-120, true, false)]
    [InlineData(-299, true, false)]
    [InlineData(-301, false, true)]
    [InlineData(-86_400, false, true)]
    [InlineData(60, false, false)]
    public async Task Flags_ByTheAgeOfTheMark_AreSetAsDocumentedAsync(int secondsFromNow, bool pending, bool degraded)
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        await MarkAsync(organizationId, _time.GetUtcNow().AddSeconds(secondsFromNow));

        (await FlagsAsync(organizationId)).Should().Be((pending, degraded), "a mark created after the request began changes nothing yet");
    }

    [Fact]
    public async Task Flags_ARecentAndAStuckMark_SetBothAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        await MarkAsync(organizationId, _time.GetUtcNow().AddMinutes(-1));
        await MarkAsync(organizationId, _time.GetUtcNow().AddMinutes(-10));

        (await FlagsAsync(organizationId)).Should().Be((true, true));
    }

    [Fact]
    public async Task Flags_AMarkThatGrowsOld_MovesFromPendingToDegradedAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        await MarkAsync(organizationId, _time.GetUtcNow().AddMinutes(-1));
        (await FlagsAsync(organizationId)).Should().Be((true, false));

        _time.Advance(TimeSpan.FromMinutes(3));
        (await FlagsAsync(organizationId)).Should().Be((true, false), "four minutes old");
        _time.Advance(TimeSpan.FromMinutes(2));

        (await FlagsAsync(organizationId)).Should().Be((false, true));
    }

    [Fact]
    public async Task Flags_AnotherOrganizationsMarks_DoNotCountAsync()
    {
        var (organizationId, _, _, _) = await ChannelWithBobAsync();
        var other = await ProvisionForAsync(Bob);
        await MarkAsync(other, _time.GetUtcNow().AddMinutes(-1));
        await MarkAsync(other, _time.GetUtcNow().AddMinutes(-10));

        (await FlagsAsync(organizationId)).Should().Be((false, false));
    }

    [Fact]
    public async Task Flags_AMentionBeforeTheWriterRan_IsPendingUntilTheWriterHasWrittenItsRowsAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hi", bob));
        _time.Advance(TimeSpan.FromSeconds(1));

        var before = await OkAsync(SyncAsync(organizationId, Bob));
        before["pending"]!.GetValue<bool>().Should().BeTrue("the change is committed and its rows are not written yet");
        before["activity"]!.AsArray().Should().BeEmpty();
        await PumpAsync<MessagePosted, MessagePostedFeedHandler>(organizationId);
        var after = await OkAsync(SyncAsync(organizationId, Bob));

        after["pending"]!.GetValue<bool>().Should().BeFalse();
        after["activity"]!.AsArray().Should().ContainSingle();
    }

    private async Task<(bool Pending, bool Degraded)> FlagsAsync(Guid organizationId)
    {
        var page = await OkAsync(SyncAsync(organizationId, Bob));
        return (page["pending"]!.GetValue<bool>(), page["degraded"]!.GetValue<bool>());
    }

    private Task MarkAsync(Guid organizationId, DateTimeOffset createdAt) =>
        ExecuteAsync("INSERT INTO messaging.feed_pending (org_id, event_id, created_at) VALUES ($1, $2, $3)", organizationId, Guid.NewGuid(), createdAt);
}
