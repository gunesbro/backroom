using System.Net;
using AwesomeAssertions;
using Npgsql;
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

/// <summary>The refresh waits for a forward of the same original that has not committed, and spans batches and conversations.</summary>
[Collection(CellCollection.Name)]
public sealed class ForwardRefreshLockTests(PostgresDatabase database, KeycloakRealm keycloak) : ForwardingTestBase(database, keycloak)
{
    [Fact]
    public async Task Refresh_WhileAForwardOfTheSameOriginalIsOpen_WaitsAndThenRefreshesTheNewCopyAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "before"))["id"]!.GetValue<Guid>();
        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, new { blocks = NoteBlocks("after") }))
        {
            edit.EnsureSuccessStatusCode();
        }

        // A forward that began before the edit: it holds the original's advisory lock and has not committed its copy yet.
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using (var advisory = new NpgsqlCommand("SELECT pg_advisory_xact_lock(1180124237, hashtext($1::text))", connection, transaction))
        {
            advisory.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = original });
            await advisory.ExecuteNonQueryAsync(CancellationToken);
        }

        var refresh = PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);
        await Task.Delay(TimeSpan.FromSeconds(1.5), CancellationToken);
        refresh.IsCompleted.Should().BeFalse("the refresh waits for the open forward");

        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, forward_of_message_id)
            VALUES (gen_random_uuid(), $1, $2, 1001, 1001, $3, gen_random_uuid(), now(), $4)
            """,
            connection, transaction))
        {
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = other });
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = alice });
            insert.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = original });
            await insert.ExecuteNonQueryAsync(CancellationToken);
        }

        await using (var counters = new NpgsqlCommand("UPDATE messaging.conversations SET change_seq = 1001, last_message_seq = 1001 WHERE id = $1", connection, transaction))
        {
            counters.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = other });
            await counters.ExecuteNonQueryAsync(CancellationToken);
        }

        await transaction.CommitAsync(CancellationToken);
        (await refresh).Should().Be(1);

        var live = Publisher.Edited.Where(payload => payload.Forward is not null).Should().ContainSingle().Subject;
        live.ConversationId.Should().Be(other);
        live.VersionSeq.Should().BeGreaterThan(1001, "the copy that committed while the refresh waited got a new change number");
        live.Forward!.Text.Should().Be("after");
    }

    [Fact]
    public async Task Refresh_OfCopiesInSeveralConversationsAcrossBatches_RefreshesEveryLiveCopyOnlyAsync()
    {
        var (organizationId, general, other, alice, _) = await TwoChannelsAsync();
        var third = await CreateChannelAsync(organizationId, Alice, "Third");
        var fourth = await CreateChannelAsync(organizationId, Alice, "Fourth");
        var original = (await SendMessageAsync(organizationId, general, Alice, "wide"))["id"]!.GetValue<Guid>();
        await SeedCopiesAsync(organizationId, other, alice, original, 120);
        await SeedCopiesAsync(organizationId, third, alice, original, 90);
        await SeedCopiesAsync(organizationId, fourth, alice, original, 10);
        // Copies the author deleted: not live, not refreshed, not counted.
        await ExecuteAsync(
            """
            INSERT INTO messaging.messages (id, org_id, conversation_id, seq, version_seq, author_account_id, client_message_id, created_at, forward_of_message_id, deleted_at)
            SELECT gen_random_uuid(), $1, $2, 2000 + g, 2000 + g, $3, gen_random_uuid(), now(), $4, now() FROM generate_series(1, 25) AS g
            """,
            organizationId, fourth, alice, original);
        await ExecuteAsync("UPDATE messaging.conversations SET change_seq = 2100, last_message_seq = 2100 WHERE id = $1", fourth);
        using (var edit = await SendAsync(HttpMethod.Patch, $"/api/v1/orgs/{organizationId}/messages/{original}", Alice, new { blocks = NoteBlocks("again") }))
        {
            edit.EnsureSuccessStatusCode();
        }

        await PumpAsync<MessageEdited, MessageEditedHandler>(organizationId);

        var live = Publisher.Edited.Where(payload => payload.Forward is not null).ToList();
        live.Should().HaveCount(220, "more than two batches, three conversations, the 25 deleted ones left out");
        live.Select(payload => payload.MessageId).Distinct().Should().HaveCount(220);
        live.GroupBy(payload => payload.ConversationId).ToDictionary(group => group.Key, group => group.Count())
            .Should().BeEquivalentTo(new Dictionary<Guid, int> { [other] = 120, [third] = 90, [fourth] = 10 });
        (await QuerySingleAsync("SELECT count(*) FROM messaging.messages WHERE forward_of_message_id = $1 AND deleted_at IS NOT NULL AND version_seq < 2100", original))
            .Should().Equal(25L);
    }

    [Fact]
    public async Task ForwardIdsLockOrder_MatchesPostgreSqlUuidOrderAsync()
    {
        var ids = new List<Guid>();
        for (var index = 0; index < 200; index++)
        {
            ids.Add(Guid.NewGuid());
        }

        // Differ in the first bytes, where .NET's Guid order (which starts at the last bytes) and PostgreSQL's disagree.
        ids.Add(new Guid("01000000-0000-0000-0000-0000000000ff"));
        ids.Add(new Guid("ff000000-0000-0000-0000-000000000001"));
        ids.Add(new Guid("00ff0000-0000-0000-0000-000000000000"));
        var expected = new List<Guid>();
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT id FROM unnest($1::uuid[]) AS id ORDER BY id", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. ids] });
        await using (var reader = await command.ExecuteReaderAsync(CancellationToken))
        {
            while (await reader.ReadAsync(CancellationToken))
            {
                expected.Add(reader.GetGuid(0));
            }
        }

        ids.Order(ForwardIds.LockOrder).Should().Equal(expected);
    }

    [Fact]
    public async Task Forward_RetriedAfterTheCopyWasDeleted_ReturnsTheStoredCopyAndCreatesNoneAsync()
    {
        var (organizationId, general, other, _, _) = await TwoChannelsAsync();
        var original = (await SendMessageAsync(organizationId, general, Alice, "x"))["id"]!.GetValue<Guid>();
        var requestId = Guid.NewGuid();
        using var first = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], requestId: requestId);
        var copy = (await ReadJsonAsync(first))["copies"]![0]!["messageId"]!.GetValue<Guid>();
        using (var deleted = await SendAsync(HttpMethod.Delete, $"/api/v1/orgs/{organizationId}/messages/{copy}", Bob, null))
        {
            deleted.EnsureSuccessStatusCode();
        }

        using var retry = await ForwardAsync(organizationId, original, Bob, [new { conversationId = other }], requestId: requestId);

        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReadJsonAsync(retry))["copies"]![0]!["messageId"]!.GetValue<Guid>().Should().Be(copy);
        (await CopyCountAsync(organizationId)).Should().Be(0, "a deleted copy no longer references its original");
    }
}
