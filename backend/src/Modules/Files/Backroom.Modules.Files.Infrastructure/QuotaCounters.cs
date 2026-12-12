using Microsoft.Extensions.Logging;
using Npgsql;

namespace Backroom.Modules.Files.Infrastructure;

/// <summary>A signed change of an organization's counters: positive adds, negative frees.</summary>
internal readonly record struct QuotaDelta(Guid OrgId, long Used, long Reserved);

/// <summary>
/// The one place that changes <c>files.org_usage</c> after a file changed state (docs/contracts/phase-2.md, flow 12, "File quota"). The caller has already
/// changed the files in its transaction, which locks their rows, and calls this last, so the order of locks is always: file rows, then counter rows in
/// <c>org_id</c> order (the lock statement), then one aggregated update. The paths that must never fail on a counter problem (delete, completion, scans,
/// expiry) get a counter that cannot go negative and a missing row repaired: when a row is missing or the change would make a counter negative, nothing is
/// subtracted; the organization's row is recomputed from its files (the state the caller just wrote) and an error is logged with ids only, and the work
/// carries on. Only the upload start is fail-closed (it creates the row itself and only adds).
/// </summary>
internal static partial class QuotaCounters
{
    private const string LockSql = "SELECT org_id FROM files.org_usage WHERE org_id = ANY($1) ORDER BY org_id FOR UPDATE";

    private const string ApplySql = """
        UPDATE files.org_usage u
        SET used_bytes = u.used_bytes + d.used, reserved_bytes = u.reserved_bytes + d.reserved
        FROM unnest($1::uuid[], $2::bigint[], $3::bigint[]) AS d(org_id, used, reserved)
        WHERE u.org_id = d.org_id AND u.used_bytes + d.used >= 0 AND u.reserved_bytes + d.reserved >= 0
        RETURNING u.org_id
        """;

    // The row exists (created empty if it was missing), is locked by this transaction, and only then the numbers are computed in their own statement:
    // under READ COMMITTED that statement sees everything committed up to now, including what a concurrent repair of the same organization just did.
    private const string CreateEmptySql = "INSERT INTO files.org_usage (org_id, used_bytes, reserved_bytes) VALUES ($1, 0, 0) ON CONFLICT DO NOTHING";

    private const string LockOneSql = "SELECT 1 FROM files.org_usage WHERE org_id = $1 FOR UPDATE";

    // Used = completed files (scanning, ready, attached), reserved = pending ones, as the table says now.
    private const string RecomputeSql = """
        UPDATE files.org_usage SET
            used_bytes = (SELECT COALESCE(sum(size), 0) FROM files.files WHERE org_id = $1 AND status IN ('scanning', 'ready', 'attached')),
            reserved_bytes = (SELECT COALESCE(sum(size), 0) FROM files.files WHERE org_id = $1 AND status = 'pending')
        WHERE org_id = $1
        """;

    /// <summary>Applies the changes (summed per organization) and repairs the rows that could not take them. <paramref name="path"/> names the caller in the error log.</summary>
    public static async Task ApplyAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<QuotaDelta> deltas, string path, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deltas);
        var sums = deltas
            .GroupBy(delta => delta.OrgId)
            .Select(group => new QuotaDelta(group.Key, group.Sum(delta => delta.Used), group.Sum(delta => delta.Reserved)))
            .Where(delta => delta.Used != 0 || delta.Reserved != 0)
            .ToList();
        if (sums.Count == 0)
        {
            return;
        }

        // The rows, locked in org_id order before any is changed: two batches over several organizations never wait for each other crosswise.
        await using (var locking = new NpgsqlCommand(LockSql, connection, transaction))
        {
            locking.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. sums.Select(delta => delta.OrgId)] });
            await using var reader = await locking.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // Only the order of the lock matters; missing rows show up below as not updated.
            }
        }

        var applied = new HashSet<Guid>();
        await using (var update = new NpgsqlCommand(ApplySql, connection, transaction))
        {
            update.Parameters.Add(new NpgsqlParameter<Guid[]> { TypedValue = [.. sums.Select(delta => delta.OrgId)] });
            update.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = [.. sums.Select(delta => delta.Used)] });
            update.Parameters.Add(new NpgsqlParameter<long[]> { TypedValue = [.. sums.Select(delta => delta.Reserved)] });
            await using var reader = await update.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(reader.GetGuid(0));
            }
        }

        foreach (var delta in sums.Where(delta => !applied.Contains(delta.OrgId)))
        {
            await RecomputeAsync(connection, transaction, delta.OrgId, cancellationToken);
            LogRepaired(logger, delta.OrgId, path);
        }
    }

    /// <summary>Creates the organization's row if it is missing, locks it and sets both counters from the files, in three statements (see <c>CreateEmptySql</c>).</summary>
    public static async Task RecomputeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await RunAsync(new NpgsqlCommand(CreateEmptySql, connection, transaction), organizationId, cancellationToken);
        await RunAsync(new NpgsqlCommand(LockOneSql, connection, transaction), organizationId, cancellationToken);
        await RunAsync(new NpgsqlCommand(RecomputeSql, connection, transaction), organizationId, cancellationToken);
    }

    private static async Task RunAsync(NpgsqlCommand command, Guid organizationId, CancellationToken cancellationToken)
    {
        await using (command)
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    [LoggerMessage(EventId = 20, Level = LogLevel.Error, Message = "The file quota counters of organization {OrganizationId} were missing or would have gone negative in {Path}; they were recomputed from the files.")]
    private static partial void LogRepaired(ILogger logger, Guid organizationId, string path);
}
