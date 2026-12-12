using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// Whether the object was uploaded with its <c>Content-Disposition</c> (<c>attachment</c> with the file's name; docs/contracts/phase-2.md, flow 6).
/// Files started before this column keep <c>false</c>: their download URL still overrides the disposition with a bare <c>attachment</c>, so an old
/// object is never served inline (it has no stored name, so it is saved under its id).
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261213100000_AddStoredDisposition")]
internal sealed class AddStoredDisposition : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE files.files ADD COLUMN disposition_stored boolean NOT NULL DEFAULT false;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("ALTER TABLE files.files DROP COLUMN disposition_stored;");
    }
}
