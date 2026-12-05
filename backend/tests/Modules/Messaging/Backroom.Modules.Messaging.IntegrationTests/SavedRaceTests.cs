using AwesomeAssertions;
using Npgsql;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// A save racing the delete of the same message, deterministic with two connections: the save holds the live message row FOR SHARE and the delete takes
/// it FOR UPDATE first, so whichever comes second waits for the first and then sees the outcome (a deleted message answers "gone"; a saved row that was
/// committed before the delete statement started is erased by it).
/// </summary>
[Collection(CellCollection.Name)]
public sealed class SavedRaceTests(PostgresDatabase database, KeycloakRealm keycloak) : SavedTestBase(database, keycloak)
{
    [Fact]
    public async Task Save_WhileTheMessageIsBeingDeleted_WaitsAndAnswersGoneAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "doomed");
        var account = Guid.CreateVersion7();
        await using var deleter = await OpenAsync(organizationId);
        await DeleteRowAsync(deleter, messageId);
        await using var saver = await OpenAsync(organizationId);

        var save = SaveRowAsync(saver, organizationId, account, messageId);
        await Task.Delay(500, CancellationToken);
        save.IsCompleted.Should().BeFalse("the save waits for the delete's lock on the message");
        await deleter.Transaction.CommitAsync(CancellationToken);

        (await save).Should().Be(1, "the message is gone");
        await saver.Transaction.CommitAsync(CancellationToken);
        (await CountAsync(messageId)).Should().Be(0);
    }

    [Fact]
    public async Task Delete_WhileASaveIsInFlight_WaitsAndErasesTheSavedRowAsync()
    {
        var (organizationId, channelId, _, _) = await ChannelWithBobAsync();
        var messageId = await SendIdAsync(organizationId, channelId, Alice, "doomed");
        var account = Guid.CreateVersion7();
        await using var saver = await OpenAsync(organizationId);
        (await SaveRowAsync(saver, organizationId, account, messageId)).Should().Be(0);
        await using var deleter = await OpenAsync(organizationId);

        var delete = DeleteRowAsync(deleter, messageId);
        await Task.Delay(500, CancellationToken);
        delete.IsCompleted.Should().BeFalse("the delete waits for the save's share lock");
        await saver.Transaction.CommitAsync(CancellationToken);
        await delete;
        await deleter.Transaction.CommitAsync(CancellationToken);

        (await CountAsync(messageId)).Should().Be(0, "no saved row outlives the deleted message");
    }

    private async Task<Session> OpenAsync(Guid organizationId)
    {
        var connection = new NpgsqlConnection(Database.ApplicationConnectionString());
        await connection.OpenAsync(CancellationToken);
        var transaction = await connection.BeginTransactionAsync(CancellationToken);
        await using var context = new NpgsqlCommand("SELECT set_config('app.org_id', $1, true)", connection, transaction);
        context.Parameters.Add(new NpgsqlParameter<string> { TypedValue = organizationId.ToString() });
        await context.ExecuteNonQueryAsync(CancellationToken);
        return new Session(connection, transaction);
    }

    private static async Task<int> SaveRowAsync(Session session, Guid organizationId, Guid account, Guid messageId)
    {
#pragma warning disable CA2100 // The store's constant statement.
        await using var command = new NpgsqlCommand(MessageStore.SaveSql, session.Connection, session.Transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = account });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz, Value = DBNull.Value });
        command.Parameters.Add(new NpgsqlParameter<bool> { TypedValue = false });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = 5000 });
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        await reader.ReadAsync(CancellationToken);
        return reader.GetInt32(0);
    }

    // The two statements of MessageStore.DeleteAsync.
    private static async Task DeleteRowAsync(Session session, Guid messageId)
    {
#pragma warning disable CA2100 // The store's constant statements.
        await using (var lockRow = new NpgsqlCommand(MessageStore.LockForDeleteSql, session.Connection, session.Transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
            await lockRow.ExecuteScalarAsync(CancellationToken);
        }

        await using var command = new NpgsqlCommand(MessageStore.DeleteSql, session.Connection, session.Transaction);
#pragma warning restore CA2100
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = 1_000_000 });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = DateTimeOffset.UtcNow });
        await command.ExecuteNonQueryAsync(CancellationToken);
    }

    private async Task<long> CountAsync(Guid messageId)
    {
        await using var connection = new NpgsqlConnection(Database.SuperuserConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM messaging.saved_items WHERE message_id = $1", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = messageId });
        return (long)(await command.ExecuteScalarAsync(CancellationToken))!;
    }

    private sealed class Session(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlConnection Connection => connection;

        public NpgsqlTransaction Transaction => transaction;

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
