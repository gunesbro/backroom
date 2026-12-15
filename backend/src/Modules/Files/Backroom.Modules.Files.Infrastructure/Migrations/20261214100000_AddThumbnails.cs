using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// Thumbnails of image files (docs/contracts/phase-2.md, flow 6, step 3 and "Server details (step 25, thumbnails)"; Phase 2 step 25) and the late purge of every
/// file that leaves within 24 hours of its creation (the recorded low of step 24).
/// <list type="bullet">
/// <item><c>files.thumbnails (org_id, file_id, width_key, storage_key, width, height)</c>: one row per width (64, 360) of a file, under row-level security, with a composite foreign
/// key to <c>files</c>. A file has a thumbnail when its rows exist; they are written in one transaction.</item>
/// <item><c>thumbnail_next_at</c> / <c>thumbnail_attempts</c> on <c>files</c>: when a ready image is due for its thumbnails (the scan job sets it when the file becomes ready, a partial index
/// finds the due ones) and how many times it was claimed; the job clears it when it is done or gives up. Existing ready and attached images are queued by this migration.</item>
/// <item><c>files_late_purge_idx</c> now also covers <c>rejected</c> files: a rejected file's object is deleted by the scan job and again at <c>final_purge_at</c> when the file was rejected
/// within 24 hours of its creation, like a deleted one.</item>
/// <item>Grants for the maintenance role, columns only: <c>SELECT</c> of <c>ready_at</c>, <c>thumbnail_next_at</c> and <c>thumbnail_attempts</c> and <c>UPDATE</c> of the last two on <c>files</c>
/// (<c>kind</c>, <c>size</c> and <c>storage_key</c> were granted before; no name, type or account is readable); on <c>thumbnails</c> <c>INSERT</c> of its columns, <c>SELECT</c> of <c>file_id</c> and
/// <c>DELETE</c> (the purge removes the rows of deleted files). <c>thumbnails</c> has no foreign key pointing at it and no cascade leaves it, so no table outside the module's schema can be reached.</item>
/// </list>
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261214100000_AddThumbnails")]
internal sealed class AddThumbnails : Migration
{
    internal const string BackfillSql = """
        UPDATE files.files f SET thumbnail_next_at = now()
        WHERE f.kind = 'image' AND f.status IN ('ready', 'attached') AND f.thumbnail_next_at IS NULL
        AND NOT EXISTS (SELECT 1 FROM files.thumbnails t WHERE t.org_id = f.org_id AND t.file_id = f.id)
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE files.thumbnails (
                org_id uuid NOT NULL,
                file_id uuid NOT NULL,
                -- The requested width: 64 or 360 pixels.
                width_key smallint NOT NULL CHECK (width_key IN (64, 360)),
                -- {org_id}/{file_id}.t{width_key}: ids only, derived from the file's key.
                storage_key text NOT NULL CHECK (char_length(storage_key) BETWEEN 1 AND 200),
                -- The real size of the WebP: never wider than the source, so possibly narrower than width_key. WebP is at most 16383 pixels on a side.
                width integer NOT NULL CHECK (width BETWEEN 1 AND 360),
                height integer NOT NULL CHECK (height BETWEEN 1 AND 16383),
                PRIMARY KEY (file_id, width_key),
                CONSTRAINT thumbnails_file_fkey FOREIGN KEY (org_id, file_id) REFERENCES files.files (org_id, id) ON DELETE CASCADE);

            ALTER TABLE files.files
                ADD COLUMN thumbnail_attempts smallint NOT NULL DEFAULT 0,
                -- Attempts given back because storage failed (a bounded count, so an outage that never ends stops being retried).
                ADD COLUMN thumbnail_refunds smallint NOT NULL DEFAULT 0,
                ADD COLUMN thumbnail_next_at timestamptz;

            -- Ready images due for their thumbnails, oldest first (the thumbnail job).
            CREATE INDEX files_thumbnail_due_idx ON files.files (thumbnail_next_at) WHERE thumbnail_next_at IS NOT NULL AND status IN ('ready', 'attached');

            -- The second delete of a file that left within 24 hours of its creation also covers rejected files.
            DROP INDEX files.files_late_purge_idx;
            CREATE INDEX files_late_purge_idx ON files.files (final_purge_at) WHERE status IN ('deleted', 'expired', 'rejected') AND object_deleted_at IS NULL AND first_purged_at IS NOT NULL;
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(FilesDbContext.Schema, "thumbnails");
        migrationBuilder.OrganizationDataSql(FilesDbContext.Schema, ["files", "thumbnails"], BackfillSql);
        migrationBuilder.GrantMaintenanceColumns(FilesDbContext.Schema, "files", ["ready_at", "thumbnail_next_at", "thumbnail_attempts", "thumbnail_refunds"], ["thumbnail_next_at", "thumbnail_attempts", "thumbnail_refunds"]);
        migrationBuilder.Sql($"""
            GRANT INSERT (org_id, file_id, width_key, storage_key, width, height) ON files.thumbnails TO {DatabaseRoles.Maintenance};
            GRANT SELECT (file_id) ON files.thumbnails TO {DatabaseRoles.Maintenance};
            GRANT DELETE ON files.thumbnails TO {DatabaseRoles.Maintenance};
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql($"""
            REVOKE SELECT (ready_at, thumbnail_next_at, thumbnail_attempts, thumbnail_refunds), UPDATE (thumbnail_next_at, thumbnail_attempts, thumbnail_refunds) ON files.files FROM {DatabaseRoles.Maintenance};
            SET LOCAL lock_timeout = '5s';

            DROP INDEX files.files_late_purge_idx;
            CREATE INDEX files_late_purge_idx ON files.files (final_purge_at) WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND first_purged_at IS NOT NULL;
            DROP INDEX files.files_thumbnail_due_idx;
            ALTER TABLE files.files DROP COLUMN thumbnail_next_at, DROP COLUMN thumbnail_attempts, DROP COLUMN thumbnail_refunds;
            DROP TABLE files.thumbnails;
            """);
    }
}
