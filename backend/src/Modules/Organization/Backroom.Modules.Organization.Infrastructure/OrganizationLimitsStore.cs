using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Organization.Application.Limits;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Infrastructure;

/// <summary>The plan limits columns with hand-written SQL in the scope's unit of work (row-level security applies).</summary>
internal sealed class OrganizationLimitsStore(DatabaseSession session) : IOrganizationLimitsStore
{
    private const string GetSql = "SELECT visible_history_days, file_quota_bytes FROM organization.organizations WHERE id = $1";

    // One statement: the locked row gives the days as they were and the stored version, the update runs only for a newer version (the
    // data-modifying CTE always runs, the final select sees the row before it). No row: no such organization; applied = false: stale.
    private const string ApplySql = """
        WITH previous AS (
            SELECT id, visible_history_days, limits_version FROM organization.organizations WHERE id = $1 FOR UPDATE),
        changed AS (
            UPDATE organization.organizations o
            SET visible_history_days = $2, file_quota_bytes = $3, limits_version = $4
            FROM previous
            WHERE o.id = previous.id AND previous.limits_version < $4
            RETURNING o.id)
        SELECT previous.visible_history_days, previous.limits_version < $4 FROM previous
        """;

    public async Task<PlanLimits?> GetAsync(Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(GetSql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PlanLimits(
            await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetInt32(0),
            await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetInt64(1));
    }

    public async Task<LimitsApplyResult> ApplyAsync(Guid organizationId, PlanLimits limits, long version, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(ApplySql, session.Connection, session.Transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        command.Parameters.Add(new NpgsqlParameter<int?> { TypedValue = limits.VisibleHistoryDays });
        command.Parameters.Add(new NpgsqlParameter<long?> { TypedValue = limits.FileQuotaBytes });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new LimitsApplyResult(LimitsApplyOutcome.UnknownOrganization, false);
        }

        if (!reader.GetBoolean(1))
        {
            return new LimitsApplyResult(LimitsApplyOutcome.Stale, false);
        }

        int? previous = await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetInt32(0);
        return new LimitsApplyResult(LimitsApplyOutcome.Applied, previous != limits.VisibleHistoryDays);
    }
}
