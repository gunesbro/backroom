using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// The only way the maintenance role writes the Files outbox (ADR 0010, "Later addition (Phase 2 step 25)"; docs/contracts/phase-2.md, "Server details (step 25, thumbnails)"): the
/// thumbnail job calls <c>files.enqueue_thumbnails_ready</c> (<c>SECURITY DEFINER</c>, search path pinned, <c>EXECUTE</c> for the maintenance role only), which hard-codes the event type
/// <c>files.thumbnails-ready.v1</c>, builds the ids-only payload itself and writes a row only for a file that is <c>attached</c> in that organization and has thumbnail rows, so the role
/// cannot write another event or an event for an arbitrary id. The role gets no privilege on <c>files.outbox</c>.
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261214120000_AddThumbnailsReadyEvent")]
internal sealed class AddThumbnailsReadyEvent : Migration
{
    // The function runs as its owner, which is subject to the forced row-level security of the outbox and of the tables it reads: it sets the organization of each row
    // transaction-locally and restores the previous value. At most 1,000 rows per call; it returns the number written.
    private const string EnqueueFunctionSql = """
        CREATE FUNCTION files.enqueue_thumbnails_ready(p_event_ids uuid[], p_org_ids uuid[], p_file_ids uuid[], p_at timestamptz)
        RETURNS integer
        LANGUAGE plpgsql
        SECURITY DEFINER
        SET search_path = pg_catalog, pg_temp
        AS $fn$
        DECLARE
            n integer := coalesce(cardinality(p_event_ids), 0);
            written integer := 0;
            -- The definer sets the organization per row, transaction-locally, and restores it (ADR 0010); hence nosemgrep below.
            previous text := current_setting('app.org_id', true); -- nosemgrep
        BEGIN
            IF n > 1000 OR n <> coalesce(cardinality(p_org_ids), 0) OR n <> coalesce(cardinality(p_file_ids), 0) OR p_at IS NULL THEN
                RAISE EXCEPTION 'invalid arguments';
            END IF;
            FOR i IN 1..n LOOP
                PERFORM pg_catalog.set_config('app.org_id', p_org_ids[i]::text, true); -- nosemgrep
                -- Only for an attached file of that organization that has its thumbnail rows; anything else is skipped.
                CONTINUE WHEN NOT EXISTS (SELECT 1 FROM files.files f WHERE f.org_id = p_org_ids[i] AND f.id = p_file_ids[i] AND f.status = 'attached')
                    OR NOT EXISTS (SELECT 1 FROM files.thumbnails t WHERE t.org_id = p_org_ids[i] AND t.file_id = p_file_ids[i]);
                INSERT INTO files.outbox (id, org_id, event_type, payload, occurred_at)
                VALUES (
                    p_event_ids[i], p_org_ids[i], 'files.thumbnails-ready.v1',
                    pg_catalog.convert_to(pg_catalog.jsonb_build_object(
                        'event_id', p_event_ids[i], 'org_id', p_org_ids[i], 'occurred_at', p_at, 'file_id', p_file_ids[i])::text, 'UTF8'),
                    p_at);
                written := written + 1;
            END LOOP;
            PERFORM pg_catalog.set_config('app.org_id', coalesce(previous, ''), true); -- nosemgrep
            RETURN written;
        END
        $fn$;

        REVOKE ALL ON FUNCTION files.enqueue_thumbnails_ready(uuid[], uuid[], uuid[], timestamptz) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION files.enqueue_thumbnails_ready(uuid[], uuid[], uuid[], timestamptz) TO backroom_maintenance;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql(EnqueueFunctionSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.Sql("DROP FUNCTION files.enqueue_thumbnails_ready(uuid[], uuid[], uuid[], timestamptz);");
    }
}
