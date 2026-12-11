using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>
/// <see cref="IPersonalDataSource"/>: the author's own messages with content, under row-level security, with no plan boundary (data rights are never limited by
/// plan visibility). Keyset by id; not a hot path (the export and erasure tools page through it), so it reads the author's rows without an index of its own:
/// the tools that use it add <c>(author_account_id, id)</c> when they arrive.
/// </summary>
internal sealed class PersonalDataSource(DatabaseSession session) : IPersonalDataSource
{
    private const string OwnMessagesSql = """
        SELECT m.id, m.conversation_id, m.created_at, m.edited_at, m.text, m.blocks
        FROM messaging.messages m
        WHERE m.author_account_id = $1 AND m.id > $2 AND m.deleted_at IS NULL AND m.text IS NOT NULL
        ORDER BY m.id
        LIMIT $3
        """;

    public async Task<IReadOnlyList<PersonalMessage>> ListOwnMessagesAsync(Guid accountId, Guid afterMessageId, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, IPersonalDataSource.MaxMessages);
        await using var command = new NpgsqlCommand(OwnMessagesSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = accountId });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = afterMessageId });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = limit });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<PersonalMessage>(limit);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new PersonalMessage(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        }

        return found;
    }
}
