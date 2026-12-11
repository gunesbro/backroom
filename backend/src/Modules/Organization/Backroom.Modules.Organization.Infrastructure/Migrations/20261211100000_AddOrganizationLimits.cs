using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Organization.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 20 (docs/contracts/phase-2.md, flow 12): the plan limits of an organization on its row (which already has
/// <c>org_id = id</c> and row-level security). <c>NULL</c> is unlimited, the default. <c>limits_version</c> is the version of the last
/// <c>OrganizationLimitsChanged</c> applied (0 = none yet). Members cannot write these columns through any endpoint.
/// </summary>
[DbContext(typeof(OrganizationDbContext))]
[Migration("20261211100000_AddOrganizationLimits")]
internal sealed class AddOrganizationLimits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("""
            ALTER TABLE organization.organizations
                ADD COLUMN visible_history_days integer CHECK (visible_history_days BETWEEN 1 AND 3650),
                ADD COLUMN file_quota_bytes bigint CHECK (file_quota_bytes > 0),
                ADD COLUMN limits_version bigint NOT NULL DEFAULT 0;
            """);
    }
}
