using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Permissions.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 24 (docs/contracts/phase-2.md, "Permissions used in Phase 2"): the system role Admin of existing organizations gets
/// <c>organization.manage-settings</c>, which shows the file usage next to the plan limits. Owner needs no row: the checker gives it every
/// permission. New organizations get the key from <c>SystemRoles</c>. Custom roles are left alone. Nothing is removed on the way down: the key
/// means nothing to older code.
/// </summary>
[DbContext(typeof(PermissionsDbContext))]
[Migration("20261213100000_AddManageSettingsPermission")]
internal sealed class AddManageSettingsPermission : Migration
{
    internal static readonly string[] Tables = ["roles", "role_permissions"];

    internal const string InsertSql = """
        INSERT INTO permissions.role_permissions (org_id, role_id, permission)
        SELECT r.org_id, r.id, 'organization.manage-settings'
        FROM permissions.roles r
        WHERE r.is_system AND r.key = 'admin'
        ON CONFLICT DO NOTHING
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.OrganizationDataSql(PermissionsDbContext.Schema, Tables, InsertSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
