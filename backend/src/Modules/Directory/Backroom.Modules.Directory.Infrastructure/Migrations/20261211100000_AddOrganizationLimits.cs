using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Directory.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 20 (docs/contracts/phase-2.md, flow 12): the plan limits operations set per organization. <c>NULL</c> is unlimited, which
/// every existing organization keeps. <c>limits_version</c> is 0 until the first change and is the version of <c>OrganizationLimitsChanged</c>.
/// </summary>
[DbContext(typeof(DirectoryDbContext))]
[Migration("20261211100000_AddOrganizationLimits")]
internal sealed class AddOrganizationLimits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("""
            ALTER TABLE directory.organizations
                ADD COLUMN visible_history_days integer CHECK (visible_history_days BETWEEN 1 AND 3650),
                ADD COLUMN file_quota_bytes bigint CHECK (file_quota_bytes > 0),
                ADD COLUMN limits_version bigint NOT NULL DEFAULT 0;
            """);
    }
}
