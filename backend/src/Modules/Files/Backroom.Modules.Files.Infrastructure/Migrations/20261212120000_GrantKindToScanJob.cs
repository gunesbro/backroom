using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// The scan job <c>files.file-scan</c> tells the uploader when a clean scan made the file ready (<c>FileReady</c> live event, docs/contracts/phase-2.md,
/// "Server details (step 22)"). The maintenance role gets <c>SELECT</c> of <c>kind</c> only (the five-valued group a client draws an icon for, never the
/// name or the detected type); a separate, additive migration, so a database that already ran <c>AddFileDeletion</c> needs no reset.
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261212120000_GrantKindToScanJob")]
internal sealed class GrantKindToScanJob : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.GrantMaintenanceColumns(FilesDbContext.Schema, "files", ["kind"], []);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql($"REVOKE SELECT (kind) ON {FilesDbContext.Schema}.files FROM {DatabaseRoles.Maintenance};");
    }
}
