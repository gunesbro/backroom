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
        // The exact set, so any extra grant fails: every column privilege and every table privilege of the role on the tables the job touches.
        var columns = await PrivilegesAsync(connection, "column_privileges", "column_name");
        columns.Should().BeEquivalentTo(
        [
            "polls.org_id:SELECT", "polls.message_id:SELECT", "polls.anonymous:SELECT", "polls.closes_at:SELECT", "polls.created_at:SELECT", "polls.closed_at:SELECT",
            "polls.closed_at:UPDATE",
            "poll_votes.org_id:SELECT", "poll_votes.message_id:SELECT",
            "messages.id:SELECT", "messages.org_id:SELECT", "messages.conversation_id:SELECT", "messages.version_seq:SELECT", "messages.version_seq:UPDATE",
            "conversations.id:SELECT", "conversations.org_id:SELECT", "conversations.change_seq:SELECT", "conversations.change_seq:UPDATE",
        ],
        "no content column (question, option text, message text, a voter) and nothing on poll_options or the outbox");
        (await PrivilegesAsync(connection, "table_privileges", null)).Should().BeEquivalentTo(["poll_votes:DELETE"], "whole-table privileges: only the delete of vote rows");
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

    private static async Task<string[]> PrivilegesAsync(NpgsqlConnection connection, string view, string? columnColumn)
    {
        var name = columnColumn is null ? "table_name" : "table_name || '.' || " + columnColumn;
        var sql = $"SELECT coalesce(string_agg({name} || ':' || privilege_type, ',' ORDER BY 1), '') FROM information_schema.{view} " +
            $"WHERE grantee = '{Role}' AND table_schema = 'messaging' AND table_name IN ('polls', 'poll_options', 'poll_votes', 'messages', 'conversations', 'outbox')";
        var list = await ScalarAsync<string>(connection, sql);
        return list.Length == 0 ? [] : list.Split(',');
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
