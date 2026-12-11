using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Organization.Application.Limits;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Infrastructure;

/// <summary>The plan limits columns with hand-written SQL in the scope's unit of work (row-level security applies).</summary>
internal sealed class OrganizationLimitsStore(DatabaseSession session) : IOrganizationLimitsStore
{
    private const string GetSql = "SELECT visible_history_days, file_quota_bytes FROM organization.organizations WHERE id = $1";

    // Only a newer version is stored; the row lock of the update serializes racing messages.
    private const string ApplySql = """
        UPDATE organization.organizations
        SET visible_history_days = $2, file_quota_bytes = $3, limits_version = $4
        WHERE id = $1 AND limits_version < $4
        """;

    private const string ExistsSql = "SELECT 1 FROM organization.organizations WHERE id = $1";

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

    public async Task<LimitsApplyOutcome> ApplyAsync(Guid organizationId, PlanLimits limits, long version, CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand(ApplySql, session.Connection, session.Transaction))
        {
            command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
            command.Parameters.Add(new NpgsqlParameter<int?> { TypedValue = limits.VisibleHistoryDays });
            command.Parameters.Add(new NpgsqlParameter<long?> { TypedValue = limits.FileQuotaBytes });
            command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = version });
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
            {
                return LimitsApplyOutcome.Applied;
            }
        }

        await using var exists = new NpgsqlCommand(ExistsSql, session.Connection, session.Transaction);
        exists.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = organizationId });
        return await exists.ExecuteScalarAsync(cancellationToken) is null ? LimitsApplyOutcome.UnknownOrganization : LimitsApplyOutcome.Stale;
    }
}
