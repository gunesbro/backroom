using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Notifications.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The <c>mention_settings</c> projection of <c>notifications.settings-changed.v1</c> (docs/contracts/phase-2.md, flow 3): a newer version
/// replaces the value, whatever order the events arrive in.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class MentionSettingsProjectionTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    [Fact]
    public async Task SettingsChanged_ArrivingOutOfOrder_EndsAtTheNewestVersionAsync()
    {
        var organizationId = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(organizationId, account, null, ignore: false, version: 1));
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(organizationId, account, null, ignore: true, version: 3));
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(organizationId, account, null, ignore: false, version: 2));

        (await SettingAsync(organizationId, account, null)).Should().Be((true, 3L), "version 2 overtook nothing: it arrived after version 3 and changes nothing");
    }

    [Fact]
    public async Task SettingsChanged_Redelivered_ChangesNothingAndTheAccountDefaultAndAConversationAreSeparateAsync()
    {
        var organizationId = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        var conversation = Guid.CreateVersion7();
        var changed = Event(organizationId, account, conversation, ignore: true, version: 5);

        (await DeliverAsync<SettingsChanged, MentionSettingsHandler>(changed)).Should().BeTrue();
        (await DeliverAsync<SettingsChanged, MentionSettingsHandler>(changed)).Should().BeFalse("the inbox skips an event it has seen");
        // The same version number for the account default is a different row: versions count per account and conversation.
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(organizationId, account, null, ignore: false, version: 1));
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(organizationId, account, null, ignore: true, version: 1));

        (await SettingAsync(organizationId, account, conversation)).Should().Be((true, 5L));
        (await SettingAsync(organizationId, account, null)).Should().Be((false, 1L), "an equal version does not replace");
        (await QuerySingleAsync("SELECT count(*) FROM messaging.mention_settings WHERE account_id = $1", account))[0].Should().Be(2L);
    }

    [Fact]
    public async Task SettingsChanged_OfAnotherOrganization_IsKeptApartAsync()
    {
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(first, account, null, ignore: true, version: 1));
        await DeliverAsync<SettingsChanged, MentionSettingsHandler>(Event(second, account, null, ignore: false, version: 1));

        (await SettingAsync(first, account, null)).Should().Be((true, 1L));
        (await SettingAsync(second, account, null)).Should().Be((false, 1L));
    }

    private static SettingsChanged Event(Guid organizationId, Guid account, Guid? conversation, bool ignore, long version) =>
        new(Guid.CreateVersion7(), organizationId, DateTimeOffset.UtcNow, account, conversation, ignore, version);

    private async Task<(bool Ignore, long Version)> SettingAsync(Guid organizationId, Guid account, Guid? conversation)
    {
        var row = await QuerySingleAsync(
            "SELECT ignore_group_mentions, version FROM messaging.mention_settings WHERE org_id = $1 AND account_id = $2 AND conversation_id IS NOT DISTINCT FROM $3::uuid",
            organizationId, account, conversation is null ? DBNull.Value : conversation.Value);
        return ((bool)row[0]!, (long)row[1]!);
    }
}
