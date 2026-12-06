using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Npgsql;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// ADR 0010 least privilege for the poll closing job: the maintenance role bypasses row-level security, so it must not read the question, an option's text or a
/// message's text, must not forge events, and may touch votes only to delete them. It has no privilege on <c>messaging.outbox</c> and may run only
/// <c>messaging.enqueue_poll_closed</c> (besides the other jobs' functions), which fixes the event type, builds an ids-only payload and writes only for a closed poll.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class PollCloseGrantsTests(PostgresDatabase database, KeycloakRealm keycloak) : PollTestBase(database, keycloak)
{
    private const string Role = "backroom_maintenance";
    private const string Function = "messaging.enqueue_poll_closed(uuid[], uuid[], uuid[], uuid[], bigint[], timestamptz)";

    [Fact]
    public async Task MaintenanceRole_Privileges_AreExactlyThePollCloseJobsAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        await ExpectAsync(connection, "polls", "SELECT", ["org_id", "message_id", "anonymous", "closes_at", "created_at", "closed_at"], ["question", "multiple", "results_visibility", "voter_count"]);
        await ExpectAsync(connection, "polls", "UPDATE", ["closed_at"], ["org_id", "message_id", "anonymous", "closes_at", "created_at", "question", "voter_count"]);
        await ExpectAsync(connection, "poll_votes", "SELECT", ["org_id", "message_id"], ["account_id", "option_id", "created_at"]);
        await ExpectAsync(connection, "poll_votes", "UPDATE", [], ["org_id", "message_id", "account_id", "option_id", "created_at"]);
        await ExpectAsync(connection, "messages", "SELECT", ["id", "org_id", "conversation_id", "version_seq"], ["text", "blocks", "author_account_id", "created_at", "seq", "deleted_at"]);
        await ExpectAsync(connection, "messages", "UPDATE", ["version_seq"], ["text", "blocks", "seq", "deleted_at", "edited_at"]);
        await ExpectAsync(connection, "conversations", "SELECT", ["id", "org_id", "change_seq"], ["name", "description", "kind", "archived_at"]);
        await ExpectAsync(connection, "conversations", "UPDATE", ["change_seq"], ["name", "description", "kind", "archived_at", "member_count"]);
        (await ScalarAsync<bool>(connection, $"SELECT has_any_column_privilege('{Role}', 'messaging.poll_options', 'SELECT') OR has_any_column_privilege('{Role}', 'messaging.poll_options', 'UPDATE')")).Should().BeFalse("option text and counts stay closed");
        (await ScalarAsync<bool>(connection, $"SELECT has_table_privilege('{Role}', 'messaging.poll_votes', 'DELETE')")).Should().BeTrue();
        foreach (var (table, privilege) in new[] { ("polls", "DELETE"), ("polls", "INSERT"), ("poll_votes", "INSERT"), ("messages", "DELETE"), ("messages", "INSERT"), ("conversations", "DELETE"), ("conversations", "INSERT") })
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_table_privilege('{Role}', 'messaging.{table}', '{privilege}')")).Should().BeFalse($"{table} {privilege}");
        }

        foreach (var privilege in new[] { "SELECT", "INSERT", "UPDATE" })
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_table_privilege('{Role}', 'messaging.outbox', '{privilege}') OR has_any_column_privilege('{Role}', 'messaging.outbox', '{privilege}')")).Should().BeFalse("outbox " + privilege);
        }

        (await ScalarAsync<bool>(connection, $"SELECT has_function_privilege('{Role}', '{Function}', 'EXECUTE')")).Should().BeTrue();
        (await ScalarAsync<bool>(connection, $"SELECT has_function_privilege(0::oid, '{Function}', 'EXECUTE')")).Should().BeFalse("PUBLIC");
        (await ScalarAsync<bool>(connection, "SELECT prosecdef AND proconfig::text LIKE '%search_path=pg_catalog, pg_temp%' FROM pg_proc WHERE proname = 'enqueue_poll_closed'")).Should().BeTrue("definer with a pinned search path");
    }

    [Fact]
    public async Task MaintenanceRole_ContentAndForgedWrites_AreRefusedAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        string[] allowed =
        [
            "SELECT org_id, message_id, anonymous, closes_at, created_at, closed_at FROM messaging.polls LIMIT 1",
            "SELECT id, org_id, conversation_id, version_seq FROM messaging.messages LIMIT 1",
            "SELECT id, org_id, change_seq FROM messaging.conversations LIMIT 1",
            "SELECT org_id, message_id FROM messaging.poll_votes LIMIT 1",
        ];
        string[] forbidden =
        [
            "SELECT question FROM messaging.polls LIMIT 1",
            "SELECT text FROM messaging.poll_options LIMIT 1",
            "SELECT account_id FROM messaging.poll_votes LIMIT 1",
            "SELECT text FROM messaging.messages LIMIT 1",
            "SELECT name FROM messaging.conversations LIMIT 1",
            "SELECT payload FROM messaging.outbox LIMIT 1",
            "UPDATE messaging.polls SET question = 'x'",
            "UPDATE messaging.messages SET text = 'x'",
            "DELETE FROM messaging.polls",
            "DELETE FROM messaging.poll_options",
            "INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at) VALUES (gen_random_uuid(), gen_random_uuid(), 'messaging.poll-closed.v1', '\\x7b7d', now())",
        ];
        foreach (var sql in allowed)
        {
            await RunAsync(connection, sql);
        }

        foreach (var sql in forbidden)
        {
            var run = () => RunAsync(connection, sql);
            (await run.Should().ThrowAsync<PostgresException>(sql)).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sql);
        }
    }

    [Fact]
    public async Task EnqueueFunction_WritesOnlyThePollClosedEventWithIdsForAClosedPollAndNothingForOtherIdsAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var (otherOrg, _) = await PollChannelAsync();
        var poll = await CreatePollAsync(organizationId, channelId, Alice, anonymous: true);
        var open = Guid.CreateVersion7();
        var version = await VersionAsync(poll);
        var now = new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);

        (await EnqueueAsync([open], [organizationId], [channelId], [poll], [version], now)).Should().Be(0, "the poll is still open");
        await ExecuteAsync("UPDATE messaging.polls SET closed_at = now() WHERE message_id = $1", poll);
        (await EnqueueAsync([open], [otherOrg], [channelId], [poll], [version], now)).Should().Be(0, "another organization's context sees no such poll");
        (await EnqueueAsync([open], [organizationId], [channelId], [poll], [version + 1], now)).Should().Be(0, "not the message's number");
        (await EnqueueAsync([open], [organizationId], [Guid.CreateVersion7()], [poll], [version], now)).Should().Be(0, "not the message's conversation");
        (await ScalarSuperAsync<long>($"SELECT count(*) FROM messaging.outbox WHERE id = '{open}'")).Should().Be(0);

        (await EnqueueAsync([open], [organizationId], [channelId], [poll], [version], now)).Should().Be(1);
        (await QuerySingleAsync("SELECT event_type, org_id FROM messaging.outbox WHERE id = $1", open)).Should().Equal("messaging.poll-closed.v1", organizationId);
    }

    [Fact]
    public async Task EnqueueFunction_WithMismatchedArrays_RaisesAndWritesNothingAsync()
    {
        var (organizationId, channelId) = await PollChannelAsync();
        var run = () => EnqueueAsync([Guid.CreateVersion7(), Guid.CreateVersion7()], [organizationId], [channelId], [Guid.CreateVersion7()], [1], DateTimeOffset.UtcNow);
        (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue);
    }

    private async Task<int> EnqueueAsync(Guid[] eventIds, Guid[] orgs, Guid[] conversations, Guid[] messages, long[] versions, DateTimeOffset occurred)
    {
        await using var connection = await OpenMaintenanceAsync();
        await using var command = new NpgsqlCommand("SELECT messaging.enqueue_poll_closed($1, $2, $3, $4, $5, $6)", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = eventIds });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = orgs });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = conversations });
        command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = messages });
        command.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = versions });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = occurred });
        return (int)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private static async Task ExpectAsync(NpgsqlConnection connection, string table, string privilege, string[] granted, string[] refused)
    {
        foreach (var column in granted)
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_column_privilege('{Role}', 'messaging.{table}', '{column}', '{privilege}')")).Should().BeTrue($"{table}.{column} {privilege}");
        }

        foreach (var column in refused)
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_column_privilege('{Role}', 'messaging.{table}', '{column}', '{privilege}')")).Should().BeFalse($"{table}.{column} {privilege}");
        }
    }

    [SuppressMessage("Security", "CA2100", Justification = "Constant statements of this test.")]
    private static async Task RunAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteScalarAsync(CancellationToken);
    }

    [SuppressMessage("Security", "CA2100", Justification = "Constant statements of this test.")]
    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private async Task<T> ScalarSuperAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        return await ScalarAsync<T>(connection, sql);
    }

    private async Task<NpgsqlConnection> OpenMaintenanceAsync()
    {
        var connection = new NpgsqlConnection(Database.MaintenanceConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }
}
