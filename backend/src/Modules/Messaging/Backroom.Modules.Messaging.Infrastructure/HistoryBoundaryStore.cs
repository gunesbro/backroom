using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Messaging.Application.History;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>The boundary probe of one conversation, under row-level security.</summary>
internal sealed class HistoryBoundaryStore(DatabaseSession session) : IHistoryBoundaryStore
{
    public async Task<BoundaryProbe?> ProbeAsync(Guid conversationId, DateTimeOffset visibleFrom, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(HistoryBoundarySql.Probe, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = conversationId });
        command.Parameters.Add(new NpgsqlParameter<DateTimeOffset> { TypedValue = visibleFrom });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new BoundaryProbe(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1), reader.GetBoolean(2))
            : null;
    }
}
