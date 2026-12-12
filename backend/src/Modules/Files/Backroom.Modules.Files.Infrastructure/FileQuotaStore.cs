using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Uploads;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary><c>files.org_usage</c> (docs/contracts/phase-2.md, flow 12, "File quota"); row-level security limits every statement to the entered organization, and each names it.</summary>
internal sealed class FileQuotaStore(DatabaseSession session) : IFileQuotaStore
{
    private const string EnsureSql = "INSERT INTO files.org_usage (org_id, used_bytes, reserved_bytes) VALUES ($1, 0, 0) ON CONFLICT DO NOTHING";

    // The row lock of the update serializes concurrent starts of the organization; the condition is checked after the lock, on the committed numbers.
    // A null quota is unlimited. No row updated: the quota would be exceeded.
    private const string ReserveSql = """
        UPDATE files.org_usage SET reserved_bytes = reserved_bytes + $2
        WHERE org_id = $1 AND ($3::bigint IS NULL OR used_bytes + reserved_bytes + $2 <= $3)
        RETURNING used_bytes + reserved_bytes
        """;

    private const string CountedSql = "SELECT used_bytes + reserved_bytes FROM files.org_usage WHERE org_id = $1";

    public async Task<long?> TryReserveAsync(Guid organizationId, long size, long? quotaBytes, CancellationToken cancellationToken)
    {
        await EnsureRowAsync(organizationId, cancellationToken);
        await using var command = new NpgsqlCommand(ReserveSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = size });
        command.Parameters.Add(new NpgsqlParameter<long?> { TypedValue = quotaBytes });
        return await command.ExecuteScalarAsync(cancellationToken) is long counted ? counted : null;
    }

    public async Task<long> CountedBytesAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(CountedSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        return await command.ExecuteScalarAsync(cancellationToken) is long counted ? counted : 0;
    }

    public async Task EnsureRowAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(EnsureSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        // A row that did not exist starts from the files, not from 0: whatever made it go missing may have left files behind (QuotaCounters).
        if (await command.ExecuteNonQueryAsync(cancellationToken) > 0)
        {
            await QuotaCounters.RecomputeAsync(session.Connection, session.Transaction, organizationId, cancellationToken);
        }
    }
}
