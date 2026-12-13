using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// The file quota's accounting (docs/contracts/phase-2.md, flow 12 "File quota"; Phase 2 step 24).
/// <list type="bullet">
/// <item><c>files.org_usage (org_id, used_bytes, reserved_bytes)</c>: one row per organization, under row-level security; the quota's lock row.
/// <c>used_bytes</c> counts files that completed their upload (scanning, ready, attached), <c>reserved_bytes</c> the declared size of uploads still
/// pending. Both are never negative.</item>
/// <item><c>files.files.reserved_bytes</c>: what the file reserves, its size while pending and 0 in every other state (<c>files_reserved_check</c>), so
/// every change of state knows what to move. Added with a constant default (a catalog change), backfilled for the pending files, then constrained.</item>
/// <item>The starting numbers of existing organizations are computed from the files that exist (<c>OrganizationDataSql</c>, which lifts and restores forced
/// row-level security in the migration's transaction): used = the sizes of scanning, ready and attached files, reserved = the sizes of pending files.
/// Organizations without files get their row when they are provisioned or at their first upload start.</item>
/// <item>Grants for the maintenance role (the expiry and scan jobs release bytes), columns only: <c>SELECT</c> and <c>UPDATE</c> of <c>reserved_bytes</c> on
/// <c>files</c>, and <c>SELECT</c> of <c>org_id</c>, <c>used_bytes</c>, <c>reserved_bytes</c> with <c>UPDATE</c> of the two counters on <c>org_usage</c>.
/// No content column (names) is readable, nothing is deleted, no cascade is reachable.</item>
/// </list>
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261213110000_AddFileQuota")]
internal sealed class AddFileQuota : Migration
{
    internal static readonly string[] Tables = ["files", "org_usage"];

    internal const string BackfillSql = """
        UPDATE files.files SET reserved_bytes = size WHERE status = 'pending' AND reserved_bytes <> size;

        INSERT INTO files.org_usage (org_id, used_bytes, reserved_bytes)
        SELECT f.org_id,
               COALESCE(sum(f.size) FILTER (WHERE f.status IN ('scanning', 'ready', 'attached')), 0),
               COALESCE(sum(f.size) FILTER (WHERE f.status = 'pending'), 0)
        FROM files.files f
        GROUP BY f.org_id
        ON CONFLICT (org_id) DO UPDATE
            SET used_bytes = EXCLUDED.used_bytes, reserved_bytes = EXCLUDED.reserved_bytes
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE files.files ADD COLUMN reserved_bytes bigint NOT NULL DEFAULT 0;

            CREATE TABLE files.org_usage (
                org_id uuid PRIMARY KEY,
                -- Completed uploads: scanning, ready and attached files.
                used_bytes bigint NOT NULL DEFAULT 0 CHECK (used_bytes >= 0),
                -- The declared size of uploads that are still pending.
                reserved_bytes bigint NOT NULL DEFAULT 0 CHECK (reserved_bytes >= 0));
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(FilesDbContext.Schema, "org_usage");
        migrationBuilder.OrganizationDataSql(FilesDbContext.Schema, Tables, BackfillSql);
        migrationBuilder.Sql("""
            ALTER TABLE files.files
                ADD CONSTRAINT files_reserved_check CHECK (reserved_bytes = CASE WHEN status = 'pending' THEN size ELSE 0 END);
            """);
        migrationBuilder.GrantMaintenanceColumns(FilesDbContext.Schema, "files", ["reserved_bytes"], ["reserved_bytes"]);
        migrationBuilder.GrantMaintenanceColumns(FilesDbContext.Schema, "org_usage", ["org_id", "used_bytes", "reserved_bytes"], ["used_bytes", "reserved_bytes"]);
        // A job that finds a counter row missing recreates it from the files (QuotaCounters).
        migrationBuilder.Sql($"GRANT INSERT (org_id, used_bytes, reserved_bytes) ON files.org_usage TO {DatabaseRoles.Maintenance};");
        migrationBuilder.Sql("""
            -- A file whose upload never completed may still receive a late PUT (the URL is valid for 15 minutes and a slow transfer outlives it): its object
            -- is deleted a second time at final_purge_at (24 hours after creation), and object_deleted_at is set only after that.
            ALTER TABLE files.files ADD COLUMN final_purge_at timestamptz, ADD COLUMN first_purged_at timestamptz;

            -- The first (or only) purge: files whose object was not deleted yet. The late purge has its own small index.
            DROP INDEX files.files_purge_idx;
            CREATE INDEX files_purge_idx ON files.files (deleted_at) WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND first_purged_at IS NULL;
            CREATE INDEX files_late_purge_idx ON files.files (final_purge_at) WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL AND first_purged_at IS NOT NULL;
            """);
        migrationBuilder.GrantMaintenanceColumns(FilesDbContext.Schema, "files", ["final_purge_at", "first_purged_at"], ["final_purge_at", "first_purged_at"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql($"""
            DROP INDEX files.files_late_purge_idx;
            DROP INDEX files.files_purge_idx;
            CREATE INDEX files_purge_idx ON files.files (deleted_at) WHERE status IN ('deleted', 'expired') AND object_deleted_at IS NULL;
            ALTER TABLE files.files DROP COLUMN final_purge_at, DROP COLUMN first_purged_at;
            REVOKE SELECT (reserved_bytes), UPDATE (reserved_bytes) ON files.files FROM {DatabaseRoles.Maintenance};
            SET LOCAL lock_timeout = '5s';

            DROP TABLE files.org_usage;
            ALTER TABLE files.files DROP CONSTRAINT files_reserved_check, DROP COLUMN reserved_bytes;
            """);
    }
}
