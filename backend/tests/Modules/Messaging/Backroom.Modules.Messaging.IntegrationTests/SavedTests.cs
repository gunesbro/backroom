using System.Net;
using AwesomeAssertions;
using Backroom.Modules.Messaging.Application.Messages;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// Saved messages (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"): <c>PUT</c> and <c>DELETE /saved/{messageId}</c>, the
/// reader's own <c>saved</c> on message reads and the live event to the person's own account group.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    [Fact]
    public async Task Put_ReadableMessage_SavesItCarriesSavedOnReadsAndAnnouncesToTheOwnAccountOnlyAsync()
    {
        var (organizationId, channelId, aliceId, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "keep this");

        using var response = await PutSavedAsync(organizationId, messageId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await ReadJsonAsync(response);
        body["messageId"]!.GetValue<Guid>().Should().Be(messageId);
        body["remindAt"].Should().BeNull();
        (await RowAsync(organizationId, bobId, messageId)).Should().Be(new SavedRow(null, null));
        (await RowAsync(organizationId, aliceId, messageId)).Should().BeNull("saving is personal");
        (await MessageInListAsync(organizationId, channelId, messageId, Bob))["saved"].Should().NotBeNull();
        (await MessageInListAsync(organizationId, channelId, messageId, Bob))["saved"]!.AsObject().Should().BeEmpty("no reminder: remindAt is left out");
        (await MessageInListAsync(organizationId, channelId, messageId, Alice))["saved"].Should().BeNull("the author did not save it");
        var live = Publisher.SavedChanges.Should().ContainSingle().Which;
        live.Should().Be(new Backroom.Modules.Realtime.Contracts.SavedChangedPayload(organizationId, bobId, messageId));
    }

    [Fact]
    public async Task Put_TheMessageAgain_ChangesNothingAndAnnouncesNothingAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "keep this");
        await SaveAsync(organizationId, messageId, Bob);

        using var again = await PutSavedAsync(organizationId, messageId, Bob);

        again.StatusCode.Should().Be(HttpStatusCode.OK);
        Publisher.SavedChanges.Should().ContainSingle();
        (await SavedCountAsync(organizationId, await AccountAsync(Bob))).Should().Be(1);
    }

    [Fact]
    public async Task Delete_SavedMessage_RemovesItIsIdempotentAndAnnouncesOnceAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "keep this");
        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromHours(2)) });

        using var removed = await DeleteSavedAsync(organizationId, messageId, Bob);
        using var again = await DeleteSavedAsync(organizationId, messageId, Bob);
        using var unknown = await DeleteSavedAsync(organizationId, Guid.NewGuid(), Bob);

        removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        again.StatusCode.Should().Be(HttpStatusCode.NoContent);
        unknown.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowAsync(organizationId, bobId, messageId)).Should().BeNull();
        Publisher.SavedChanges.Should().HaveCount(2, "the save and the first removal; repeats change nothing");
        (await MessageInListAsync(organizationId, channelId, messageId, Bob))["saved"].Should().BeNull();
    }

    [Fact]
    public async Task Delete_AfterLosingAccess_StillRemovesTheOwnRowAsync()
    {
        var (organizationId, _, _, bobId) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", bobId);
        var messageId = await SendIdAsync(organizationId, privateId, Alice, "secret text");
        await SaveAsync(organizationId, messageId, Bob);
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/conversations/{privateId}/members/{bobId}", Alice, null))
        {
        }

        using var response = await DeleteSavedAsync(organizationId, messageId, Bob);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RowAsync(organizationId, bobId, messageId)).Should().BeNull();
    }

    [Fact]
    public async Task Put_UnknownUnreadableOrDeletedMessage_IsMessageNotFoundEvenForOwnerAndAdminAsync()
    {
        var (organizationId, _, _, bobId) = await ChannelWithBobAsync();
        var privateId = await CreatePrivateChannelAsync(organizationId, Alice, "secret", await AddSilentMemberAsync(organizationId));
        var secret = await SendIdAsync(organizationId, privateId, Alice, "secret text");
        var deletedChannel = await CreateChannelAsync(organizationId, Alice, "open");
        var deleted = await SendIdAsync(organizationId, deletedChannel, Alice, "to delete");
        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{deleted}", Alice, null))
        {
        }

        // Bob: a member of the organization, not of the private channel. Alice (owner of the organization) saves her deleted message: gone too.
        foreach (var (username, id) in new[] { (Bob, secret), (Bob, Guid.NewGuid()), (Alice, deleted) })
        {
            using var response = await PutSavedAsync(organizationId, id, username);
            response.StatusCode.Should().Be(HttpStatusCode.NotFound, $"{username} {id}");
            (await ErrorCodeAsync(response)).Should().Be("messaging.message_not_found");
        }

        (await SavedCountAsync(organizationId, bobId)).Should().Be(0);
    }

    [Fact]
    public async Task Put_ReplyInAThread_SavesTheReplyAndTheListNamesTheThreadAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var root = await SendIdAsync(organizationId, channelId, Alice, "root");
        var reply = await ReplyInThreadAsync(organizationId, channelId, root, Alice, "[{\"type\":\"paragraph\",\"children\":[{\"type\":\"text\",\"text\":\"a reply\"}]}]");
        var replyId = reply["message"]!["id"]!.GetValue<Guid>();

        await SaveAsync(organizationId, replyId, Bob);

        var item = (await SavedPageAsync(organizationId, Bob))["items"]![0]!;
        item["message"]!["id"]!.GetValue<Guid>().Should().Be(replyId);
        item["conversationId"]!.GetValue<Guid>().Should().Be(channelId, "a reply is read in its parent conversation");
        item["threadId"]!.GetValue<Guid>().Should().NotBe(channelId);
        item["message"]!["saved"].Should().NotBeNull();
        (await SavedCountAsync(organizationId, bobId)).Should().Be(1);
    }

    [Fact]
    public async Task Put_AtTheLimit_ReturnsSavedLimitButARepeatStillWorksAndRoomComesBackAfterARemovalAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var first = await SendIdAsync(organizationId, channelId, Alice, "first");
        var next = await SendIdAsync(organizationId, channelId, Alice, "next");
        await SaveAsync(organizationId, first, Bob);

        // 4,999 more rows for messages that exist (seeded in one statement), so the person holds exactly the limit.
        await ExecuteAsync(
            """
            WITH seeded AS (
                INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
                SELECT gen_random_uuid(), $1, $2, 100 + n, 100 + n, $3, gen_random_uuid(), 'seeded', '[]'::jsonb, now()
                FROM generate_series(1, 4999) AS n
                RETURNING id)
            INSERT INTO messaging.saved_items (org_id, account_id, message_id, created_at) SELECT $1, $4, id, now() FROM seeded
            """,
            organizationId, channelId, await AccountAsync(Alice), bobId);
        (await SavedCountAsync(organizationId, bobId)).Should().Be(MessageService.MaxSavedItems);

        using var refused = await PutSavedAsync(organizationId, next, Bob);
        using var repeat = await PutSavedAsync(organizationId, first, Bob, new { remindAt = In(TimeSpan.FromHours(1)) });

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ErrorCodeAsync(refused)).Should().Be("messaging.saved_limit");
        repeat.StatusCode.Should().Be(HttpStatusCode.OK, "a message already saved takes no new room");
        using (await DeleteSavedAsync(organizationId, first, Bob))
        {
        }

        using var room = await PutSavedAsync(organizationId, next, Bob);
        room.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Put_ConcurrentSavesAtTheEdgeOfTheLimit_NeverPassItAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var ids = new List<Guid>();
        for (var n = 0; n < 6; n++)
        {
            ids.Add(await SendIdAsync(organizationId, channelId, Alice, "m" + n));
        }

        await ExecuteAsync(
            """
            WITH seeded AS (
                INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, text, blocks, created_at)
                SELECT gen_random_uuid(), $1, $2, 100 + n, 100 + n, $3, gen_random_uuid(), 'seeded', '[]'::jsonb, now()
                FROM generate_series(1, 4997) AS n
                RETURNING id)
            INSERT INTO messaging.saved_items (org_id, account_id, message_id, created_at) SELECT $1, $4, id, now() FROM seeded
            """,
            organizationId, channelId, await AccountAsync(Alice), bobId);

        var results = await Task.WhenAll(ids.Select(async id =>
        {
            using var response = await PutSavedAsync(organizationId, id, Bob);
            return response.StatusCode;
        }));

        results.Count(status => status == HttpStatusCode.OK).Should().Be(3, "room for exactly three more");
        results.Count(status => status == HttpStatusCode.Conflict).Should().Be(3);
        (await SavedCountAsync(organizationId, bobId)).Should().Be(MessageService.MaxSavedItems);
    }

    [Fact]
    public async Task Delete_OfTheMessage_ErasesEveryonesSavedEntryAtOnceAsync()
    {
        var (organizationId, channelId, aliceId, bobId) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "soon gone");
        await SaveAsync(organizationId, messageId, Bob, new { remindAt = In(TimeSpan.FromHours(1)) });
        await SaveAsync(organizationId, messageId, Alice);

        using (await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{messageId}", Alice, null))
        {
        }

        (await SavedCountAsync(organizationId, bobId)).Should().Be(0);
        (await SavedCountAsync(organizationId, aliceId)).Should().Be(0);
        (await SavedIdsAsync(organizationId, Bob)).Should().BeEmpty();
    }

    [Fact]
    public async Task Put_ReferenceRowOfABroadcastReply_SavesTheReplyAsync()
    {
        var (organizationId, channelId, _, bobId) = await ChannelWithBobAsync();
        var root = await SendIdAsync(organizationId, channelId, Alice, "root");
        using var sent = await PostAsync(
            $"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages/{root}/replies",
            Alice,
            new { clientMessageId = Guid.NewGuid(), text = "also here", alsoSendToChannel = true });
        sent.EnsureSuccessStatusCode();
        var reply = (await ReadJsonAsync(sent))["message"]!["id"]!.GetValue<Guid>();
        var page = await GetAsync($"/api/v1/orgs/{organizationId}/conversations/{channelId}/messages?limit=100", Bob);
        var reference = (await ReadJsonAsync(page))["items"]!.AsArray().Single(item => item!["broadcastOf"] is not null)!["id"]!.GetValue<Guid>();

        await SaveAsync(organizationId, reference, Bob);

        (await RowAsync(organizationId, bobId, reply)).Should().NotBeNull("the save of the reference row is the reply's");
        (await RowAsync(organizationId, bobId, reference)).Should().BeNull();
        (await MessageInListAsync(organizationId, channelId, reference, Bob))["saved"].Should().NotBeNull("the row shows its reply's saved state");
        using (await DeleteSavedAsync(organizationId, reference, Bob))
        {
        }

        (await RowAsync(organizationId, bobId, reply)).Should().BeNull();
    }
}
