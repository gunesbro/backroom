using AwesomeAssertions;
using Npgsql;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// ADR 0010 least privilege for the reminder job: the maintenance role bypasses row-level security, so it must not be able to forge events or read
/// content. It reads ids and the two reminder times of <c>saved_items</c>, updates only <c>reminded_at</c>, has no privilege on
/// <c>messaging.outbox</c> and may run only <c>messaging.enqueue_reminder_due</c>, which fixes the event type and builds an ids-only payload.
/// </summary>
[Collection(CellCollection.Name)]
[Trait("Category", "Privacy")]
public sealed class SavedMaintenanceGrantsTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    private const string Role = "backroom_maintenance";

    [Fact]
    public async Task MaintenanceRole_Privileges_AreExactlyTheReminderJobsAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        foreach (var column in new[] { "org_id", "account_id", "message_id", "remind_at", "reminded_at" })
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_column_privilege('{Role}', 'messaging.saved_items', '{column}', 'SELECT')")).Should().BeTrue(column);
        }

        (await ScalarAsync<bool>(connection, $"SELECT has_column_privilege('{Role}', 'messaging.saved_items', 'created_at', 'SELECT')")).Should().BeFalse();
        (await ScalarAsync<bool>(connection, $"SELECT has_column_privilege('{Role}', 'messaging.saved_items', 'reminded_at', 'UPDATE')")).Should().BeTrue();
        foreach (var column in new[] { "org_id", "account_id", "message_id", "remind_at", "created_at" })
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_column_privilege('{Role}', 'messaging.saved_items', '{column}', 'UPDATE')")).Should().BeFalse(column);
        }

        foreach (var privilege in new[] { "INSERT", "DELETE" })
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_table_privilege('{Role}', 'messaging.saved_items', '{privilege}')")).Should().BeFalse(privilege);
        }

        // No content column of messages and no privilege at all on the outbox or on the membership data.
        // Messages: exactly what the poll closing job needs (ids, the conversation and the version number; it may set only the version number), no table
        // privilege, no content column.
        (await ScalarAsync<string>(connection,
            "SELECT string_agg(column_name || ':' || privilege_type, ',' ORDER BY column_name, privilege_type) FROM information_schema.column_privileges " +
            $"WHERE grantee = '{Role}' AND table_schema = 'messaging' AND table_name = 'messages'"))
            .Should().Be("conversation_id:SELECT,id:SELECT,org_id:SELECT,version_seq:SELECT,version_seq:UPDATE");
        (await ScalarAsync<long>(connection, $"SELECT count(*) FROM information_schema.table_privileges WHERE grantee = '{Role}' AND table_schema = 'messaging' AND table_name = 'messages'")).Should().Be(0);
        (await ScalarAsync<bool>(connection, $"SELECT has_any_column_privilege('{Role}', 'messaging.conversation_members', 'SELECT')")).Should().BeFalse();
        foreach (var privilege in new[] { "SELECT", "INSERT", "UPDATE", "DELETE" })
        {
            (await ScalarAsync<bool>(connection, $"SELECT has_table_privilege('{Role}', 'messaging.outbox', '{privilege}') OR (CASE WHEN '{privilege}' = 'DELETE' THEN false ELSE has_any_column_privilege('{Role}', 'messaging.outbox', '{privilege}') END)")).Should().BeFalse("outbox " + privilege);
        }

        // Of the functions in the schema it may run only the one of each job (this one, the scheduled messages' and the polls', tested with them).
        (await ScalarAsync<bool>(connection, $"SELECT has_function_privilege('{Role}', 'messaging.enqueue_reminder_due(uuid[], uuid[], uuid[], uuid[], timestamptz)', 'EXECUTE')")).Should().BeTrue();
        (await ScalarAsync<long>(connection,
            $"SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'messaging' AND p.proname NOT IN ('enqueue_reminder_due', 'enqueue_scheduled_due', 'enqueue_poll_closed') AND has_function_privilege('{Role}', p.oid, 'EXECUTE')"))
            .Should().Be(0);
    }

    [Fact]
    public async Task EnqueueFunction_IsDefinerWithAPinnedSearchPathAndNotCallableByPublicAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        (await ScalarAsync<bool>(connection, "SELECT prosecdef FROM pg_proc WHERE proname = 'enqueue_reminder_due'")).Should().BeTrue();
        (await ScalarAsync<bool>(connection, "SELECT proconfig::text LIKE '%search_path=pg_catalog, pg_temp%' FROM pg_proc WHERE proname = 'enqueue_reminder_due'")).Should().BeTrue();
        (await ScalarAsync<bool>(connection, "SELECT has_function_privilege(0::oid, 'messaging.enqueue_reminder_due(uuid[], uuid[], uuid[], uuid[], timestamptz)', 'EXECUTE')")).Should().BeFalse("PUBLIC");
    }

    [Fact]
    public async Task EnqueueFunction_WritesOnlyTheReminderEventWithIdsAsync()
    {
        var (org, channelId, _, _) = await ChannelWithBobAsync();
        var message = await SendIdAsync(org, channelId, Alice, "x");
        var eventId = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        var occurred = new DateTimeOffset(DateTimeOffset.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        await ExecuteAsync(
            "INSERT INTO messaging.saved_items (org_id, account_id, message_id, remind_at, reminded_at, created_at) VALUES ($1, $2, $3, $4, $4, $4)",
            org, account, message, occurred);
        await using var connection = await OpenMaintenanceAsync();
        await using (var command = new NpgsqlCommand("SELECT messaging.enqueue_reminder_due($1, $2, $3, $4, $5)", connection))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [eventId] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [org] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [account] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [message] });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = occurred });
            (await command.ExecuteScalarAsync(CancellationToken)).Should().Be(1);
        }

        await using var read = new NpgsqlConnection(Database.SuperuserConnectionString);
        await read.OpenAsync(CancellationToken);
        await using var query = new NpgsqlCommand("SELECT event_type, convert_from(payload, 'UTF8') FROM messaging.outbox WHERE id = $1", read);
        query.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = eventId });
        await using var result = await query.ExecuteReaderAsync(CancellationToken);
        (await result.ReadAsync(CancellationToken)).Should().BeTrue();
        result.GetString(0).Should().Be("messaging.reminder-due.v1");
        var payload = System.Text.Json.JsonDocument.Parse(result.GetString(1)).RootElement;
        payload.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo("event_id", "org_id", "occurred_at", "account_id", "message_id");
        payload.GetProperty("message_id").GetGuid().Should().Be(message);
    }

    [Fact]
    public async Task EnqueueFunction_WithIdsThatAreNotAClaim_WritesNothingAsync()
    {
        var eventId = Guid.CreateVersion7();
        await using var connection = await OpenMaintenanceAsync();
        await using (var command = new NpgsqlCommand("SELECT messaging.enqueue_reminder_due($1, $2, $3, $4, $5)", connection))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [eventId] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
            (await command.ExecuteScalarAsync(CancellationToken)).Should().Be(0);
        }

        await using var read = new NpgsqlConnection(Database.SuperuserConnectionString);
        await read.OpenAsync(CancellationToken);
        (await ScalarAsync<long>(read, $"SELECT count(*) FROM messaging.outbox WHERE id = '{eventId}'")).Should().Be(0);
    }

    [Fact]
    public async Task EnqueueFunction_WithMismatchedArrays_RaisesAndWritesNothingAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        var run = async () =>
        {
            await using var command = new NpgsqlCommand("SELECT messaging.enqueue_reminder_due($1, $2, $3, $4, $5)", connection);
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7(), Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [Guid.CreateVersion7()] });
            command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
            await command.ExecuteScalarAsync(CancellationToken);
        };
        (await run.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be(PostgresErrorCodes.InvalidParameterValue);
    }

    [Fact]
    public async Task MaintenanceRole_DirectOutboxAccess_IsRefusedAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        string[] forbidden =
        [
            "INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at) VALUES (gen_random_uuid(), gen_random_uuid(), 'messaging.message-posted.v1', '\\x00', now())",
            "SELECT 1 FROM messaging.outbox LIMIT 1",
            "UPDATE messaging.outbox SET event_type = 'x' WHERE false",
            "UPDATE messaging.saved_items SET remind_at = now() WHERE false",
        ];
        foreach (var sql in forbidden)
        {
            var run = async () =>
            {
#pragma warning disable CA2100 // Constant statements of this test.
                await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
                await command.ExecuteScalarAsync(CancellationToken);
            };
            (await run.Should().ThrowAsync<PostgresException>(sql)).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sql);
        }
    }

    private async Task<NpgsqlConnection> OpenMaintenanceAsync()
    {
        var connection = new NpgsqlConnection(Database.MaintenanceConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }

#pragma warning disable CA2100 // Constant statements of this test.
    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(CancellationToken))!;
    }
#pragma warning restore CA2100
}
