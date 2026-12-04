using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Forwarding;
using Backroom.Modules.Messaging.Contracts;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>A copy shows its original as it is now: an edit or a delete of the original reaches the copies' reads, their change feed and the live event.</summary>
[Collection(CellCollection.Name)]
public sealed class ForwardCopiesFollowTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    [Fact]
    public async Task Edit_OfTheOriginal_ShowsInTheCopiesReadsTheirChangesAndTheLiveEventAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "before"))["id"]!.GetValue<Guid>();
        var copy = (await ForwardToAsync(organizationId, original, Bob, other))[other];
        var before = (await MessageAsync(organizationId, other, copy, Alice))["versionSeq"]!.GetValue<long>();
        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, new { blocks = NoteBlocks("after") }))
        {
            edit.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await MessageAsync(organizationId, other, copy, Alice))["forward"]!["text"]!.GetValue<string>().Should().Be("after", "a read always shows the original's current content");
        var ran = await PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);

        ran.Should().Be(1);
        var changed = await HistoryAsync(organizationId, other, Alice, $"?changed_after={before}");
        changed.Select(item => item!["id"]!.GetValue<Guid>()).Should().Contain(copy);
        changed.Single(item => item!["id"]!.GetValue<Guid>() == copy)!["forward"]!["text"]!.GetValue<string>().Should().Be("after");
        var live = Publisher.Edited.Where(payload => payload.Forward is not null).ToList();
        var payload = live.Should().ContainSingle().Subject;
        (payload.MessageId, payload.ConversationId).Should().Be((copy, other));
        payload.Forward!.Text.Should().Be("after");
        payload.Forward.Deleted.Should().BeFalse();
        payload.VersionSeq.Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task Delete_OfTheOriginal_ShowsDeletedWithoutContentAndKeepsTheCopyAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "going away"))["id"]!.GetValue<Guid>();
        using var forwarded = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], NoteBlocks("my note"));
        var copy = (await ReadJsonAsync(forwarded))["copies"]![0]!["messageId"]!.GetValue<Guid>();
        var before = (await MessageAsync(organizationId, other, copy, Alice))["versionSeq"]!.GetValue<long>();
        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, null))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var ran = await PumpAsync<MessageDeleted, MessageDeletedHandler>(organizationId);

        ran.Should().Be(1);
        var read = await MessageAsync(organizationId, other, copy, Alice);
        read["deletedAt"].Should().BeNull("the copy itself stays");
        read["text"]!.GetValue<string>().Should().Be("my note");
        read["forward"]!["deleted"]!.GetValue<bool>().Should().BeTrue();
        read["forward"]!["text"].Should().BeNull();
        read["forward"]!["authorAccountId"].Should().BeNull();
        read["forward"]!["originalMessageId"].Should().BeNull();
        (await HistoryAsync(organizationId, other, Alice, $"?changed_after={before}")).Select(item => item!["id"]!.GetValue<Guid>()).Should().Contain(copy);
        var live = Publisher.Edited.Where(payload => payload.Forward is not null).Should().ContainSingle().Subject;
        live.Forward!.Deleted.Should().BeTrue();
        live.Forward.Text.Should().BeNull();
    }

    [Fact]
    public async Task Edit_OfTheOriginalWithMoreThanOneBatchOfCopies_RefreshesEveryCopyOnceAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "popular"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 100);
        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, new { blocks = NoteBlocks("changed") }))
        {
            edit.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);

        var live = Publisher.Edited.Where(payload => payload.Forward is not null).ToList();
        live.Should().HaveCount(100);
        live.Select(payload => payload.MessageId).Distinct().Should().HaveCount(100);
        live.Select(payload => payload.VersionSeq).Distinct().Should().HaveCount(100, "each copy takes its own change number");
        (await QuerySingleAsync(
            "SELECT count(*) FROM messaging.messages WHERE forward_of_message_id = $1 AND version_seq > 1100", original)).Should().Equal(100L);
    }

    [Fact]
    public async Task EditEvent_Redelivered_ChangesNothingTwiceAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "once"))["id"]!.GetValue<Guid>();
        await ForwardToAsync(organizationId, original, Bob, other);
        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, new { blocks = NoteBlocks("twice") }))
        {
            edit.EnsureSuccessStatusCode();
        }

        var first = await PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);
        var second = await PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);

        (first, second).Should().Be((1, 0));
        Publisher.Edited.Count(payload => payload.Forward is not null).Should().Be(1);
    }
}
