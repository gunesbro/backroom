using AwesomeAssertions;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>Sync with <c>Features:ReadState</c> off: the conversations carry no read state and the snapshot has no open mentions (a mirror of the conversation list).</summary>
[Collection(CellCollection.Name)]
public sealed class SyncReadStateOffTests(PostgresDatabase database, KeycloakRealm keycloak) : SyncTestBase(database, keycloak)
{
    protected override bool ReadStateEnabled => false;

    [Fact]
    public async Task Sync_WithReadStateOff_CarriesNoReadStateAndNoOpenMentionsAsync()
    {
        var (organizationId, channelId, _, bob) = await ChannelWithBobAsync();
        await SendBlocksAsync(organizationId, channelId, Alice, MentionBlocks("hi", bob));

        var delta = await OkAsync(SyncAsync(organizationId, Bob));
        var snapshot = await OkAsync(SnapshotAsync(organizationId, Bob));

        ConversationIds(delta).Should().Equal(channelId);
        delta["conversations"]![0]!["readState"].Should().BeNull();
        ConversationIds(snapshot).Should().Equal(channelId);
        snapshot["conversations"]![0]!["readState"].Should().BeNull();
        snapshot["openMentions"].Should().BeNull();
        snapshot["followedThreads"].Should().NotBeNull("threads are on");
    }
}
