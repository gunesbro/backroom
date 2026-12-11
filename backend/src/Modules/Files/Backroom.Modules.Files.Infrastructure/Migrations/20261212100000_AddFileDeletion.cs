using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// Attachments and deletion (docs/contracts/phase-2.md, flow 6, steps 4 and 6; Phase 2 step 22).
/// <list type="bullet">
/// <item><c>message_id</c>: the message an attached file belongs to (set when it is attached, kept when it is deleted).</item>
/// <item><c>deleted_at</c>: when a file became <c>deleted</c> or <c>expired</c>; <c>object_deleted_at</c>: when the purge job removed its object.</item>
/// <item>Partial indexes for the two jobs: the 24-hour expiry of unattached uploads (<c>files.upload-expiry</c>) and the object purge
/// (<c>files.object-purge</c>, objects of deleted and expired files within the hour).</item>
/// <item>Grants for the maintenance role, columns only: <c>SELECT</c> of <c>deleted_at</c> and <c>object_deleted_at</c> (the scan job's grants of
/// <c>id</c>, <c>org_id</c>, <c>status</c>, <c>storage_key</c> and <c>created_at</c> stay), <c>UPDATE</c> of the same two (and the existing <c>status</c>).
/// Neither job reads a name, a type or an account, and neither deletes rows, so no cascade is reachable.</item>
/// </list>
/// The table is small at this point (Phase 2 step 21 shipped files behind a flag), and the new columns are nullable without defaults, so the change is a
/// catalog update; the indexes are built in the same short transaction.
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261212100000_AddFileDeletion")]
internal sealed class AddFileDeletion : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE files.files
                ADD COLUMN message_id uuid,
                ADD COLUMN deleted_at timestamptz,
                ADD COLUMN object_deleted_at timestamptz,
                ADD COLUMN purge_attempts smallint NOT NULL DEFAULT 0,
                ADD COLUMN purge_next_at timestamptz,
                ADD CONSTRAINT files_attached_check CHECK (status <> 'attached' OR message_id IS NOT NULL),
                ADD CONSTRAINT files_deleted_check CHECK (status NOT IN ('deleted', 'expired') OR deleted_at IS NOT NULL);

            -- The files of a message (release on delete, one probe per deleted message).
            CREATE INDEX files_message_idx ON files.files (org_id, message_id) WHERE message_id IS NOT NULL;

            -- Uploads nobody attached, oldest first (the expiry job's 24 hours).
            CREATE INDEX files_unattached_idx ON files.files (created_at) WHERE status IN ('pending', 'ready');

            -- Deleted and expired files whose object is still in storage, oldest first (the purge job).
            CREATE INDEX files_purge_idx ON files.files (deleted_at) WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL;
            """);
        migrationBuilder.GrantMaintenanceColumns(FilesDbContext.Schema, "files", ["deleted_at", "object_deleted_at", "purge_attempts", "purge_next_at", "kind"], ["deleted_at", "object_deleted_at", "purge_attempts", "purge_next_at"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql($"""
            REVOKE SELECT (deleted_at, object_deleted_at, purge_attempts, purge_next_at, kind), UPDATE (deleted_at, object_deleted_at, purge_attempts, purge_next_at) ON files.files FROM {DatabaseRoles.Maintenance};
            SET LOCAL lock_timeout = '5s';

            DROP INDEX files.files_purge_idx;
            DROP INDEX files.files_unattached_idx;
            DROP INDEX files.files_message_idx;
            ALTER TABLE files.files
                DROP CONSTRAINT files_deleted_check,
                DROP CONSTRAINT files_attached_check,
                DROP COLUMN purge_next_at,
                DROP COLUMN purge_attempts,
                DROP COLUMN object_deleted_at,
                DROP COLUMN deleted_at,
                DROP COLUMN message_id;
            """);
    }
}
