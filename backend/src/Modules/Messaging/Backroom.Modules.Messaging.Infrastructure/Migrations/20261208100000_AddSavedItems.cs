using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 18 (docs/contracts/phase-2.md, flow 2 "Pins and saved messages", flow 5 "Reminders" and "Server details (step 18, saved and reminders)"):
/// <c>messaging.saved_items</c>, a person's saved messages with an optional reminder. Personal state: every statement also names the account.
/// <list type="bullet">
/// <item>Primary key <c>(org_id, account_id, message_id)</c>: a repeat is one row; the person's rows are a key prefix.</item>
/// <item><c>saved_items_list_idx</c> serves the saved list (newest saved first, keyset on the two last columns, at most 5,000 rows per person).
/// <c>saved_items_reminders_idx</c> (partial, pending reminders) serves the Reminders tab (soonest first). <c>saved_items_due_idx</c> (partial,
/// pending reminders by time) serves the reminder job across organizations. <c>saved_items_message_idx</c> serves the erasure when a message is deleted.</item>
/// <item><c>remind_at</c> is the time asked for and <c>reminded_at</c> the time the job claimed the row: a reminder is pending while
/// <c>remind_at</c> is set and <c>reminded_at</c> is not. Setting a new reminder clears <c>reminded_at</c>.</item>
/// <item>The foreign key to <c>messages (id)</c> is single-column like <c>pins</c>; a delete keeps the message row, so the delete statement erases
/// the rows itself.</item>
/// <item>The maintenance role (docs/adr/0010) runs the reminder job: it reads only ids and the two times of <c>saved_items</c>, updates only
/// <c>reminded_at</c>, and writes the event through <c>messaging.enqueue_reminder_due</c>, a <c>SECURITY DEFINER</c> function that
/// hard-codes the type <c>messaging.reminder-due.v1</c>, builds the ids-only payload and writes it only for a saved row claimed at exactly the given
/// time; the role has no privilege on <c>messaging.outbox</c> itself (it could forge any event for any organization); it reads no content and no access data. The read-access check happens in the consumer, in the organization's own context.</item>
/// </list>
/// New and empty: no data step.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261208100000_AddSavedItems")]
internal sealed class AddSavedItems : Migration
{
    private static readonly string[] s_select = ["org_id", "account_id", "message_id", "remind_at", "reminded_at"];
    private static readonly string[] s_update = ["reminded_at"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.saved_items (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                message_id uuid NOT NULL,
                remind_at timestamptz,
                reminded_at timestamptz,
                created_at timestamptz NOT NULL,
                PRIMARY KEY (org_id, account_id, message_id),
                CHECK (remind_at IS NOT NULL OR reminded_at IS NULL),
                FOREIGN KEY (message_id) REFERENCES messaging.messages (id) ON DELETE CASCADE);

            CREATE INDEX saved_items_list_idx ON messaging.saved_items (org_id, account_id, created_at DESC, message_id DESC);
            CREATE INDEX saved_items_reminders_idx ON messaging.saved_items (org_id, account_id, remind_at, message_id)
                WHERE remind_at IS NOT NULL AND reminded_at IS NULL;
            CREATE INDEX saved_items_due_idx ON messaging.saved_items (remind_at)
                WHERE remind_at IS NOT NULL AND reminded_at IS NULL;
            CREATE INDEX saved_items_message_idx ON messaging.saved_items (message_id);
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "saved_items");

        // The reminder job (docs/adr/0010): bounded batches over saved_items_due_idx. No cascades.
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "saved_items", s_select, s_update);

        // The only way the role writes the outbox: one function that fixes the event type and builds the ids-only payload (JSON, snake_case, as
        // IntegrationEventSerializer writes ReminderDue). It checks the arrays, cannot be told another type, and writes an event only for a saved row claimed at exactly that time.
        migrationBuilder.Sql($"""
            CREATE FUNCTION messaging.enqueue_reminder_due(
                event_ids uuid[], org_ids uuid[], account_ids uuid[], message_ids uuid[], occurred timestamptz)
            RETURNS integer
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp
            AS $fn$
            DECLARE
                written integer := 0;
                previous text;
                item record;
            BEGIN
                IF event_ids IS NULL OR org_ids IS NULL OR account_ids IS NULL OR message_ids IS NULL OR occurred IS NULL
                    OR cardinality(event_ids) > 1000
                    OR cardinality(event_ids) <> cardinality(org_ids)
                    OR cardinality(event_ids) <> cardinality(account_ids)
                    OR cardinality(event_ids) <> cardinality(message_ids)
                    OR array_position(event_ids, NULL) IS NOT NULL OR array_position(org_ids, NULL) IS NOT NULL
                    OR array_position(account_ids, NULL) IS NOT NULL OR array_position(message_ids, NULL) IS NOT NULL THEN
                    RAISE EXCEPTION 'invalid reminder batch' USING ERRCODE = '22023';
                END IF;

                -- The outbox and saved_items are under forced row-level security, which applies to this function's owner too: each row is handled in its
                -- own organization's context (which also lets it see that organization's saved rows), and the caller's setting is put back. A row is
                -- written only for a saved item whose reminder was claimed at exactly `occurred`: ids that are not such a claim write nothing.
                -- The definer sets the organization per row, transaction-locally, and restores it (ADR 0010); hence nosemgrep below.
                previous := coalesce(current_setting('app.org_id', true), ''); -- nosemgrep
                FOR item IN
                    SELECT t.id, t.org_id, t.account_id, t.message_id
                    FROM unnest(event_ids, org_ids, account_ids, message_ids) AS t(id, org_id, account_id, message_id)
                LOOP
                    PERFORM set_config('app.org_id', item.org_id::text, true); -- nosemgrep
                    INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at)
                    SELECT item.id, item.org_id, 'messaging.reminder-due.v1',
                        convert_to(jsonb_build_object(
                            'event_id', item.id, 'org_id', item.org_id,
                            'occurred_at', to_char(occurred AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
                            'account_id', item.account_id, 'message_id', item.message_id)::text, 'UTF8'),
                        occurred
                    WHERE EXISTS (
                        SELECT 1 FROM messaging.saved_items s
                        WHERE s.org_id = item.org_id AND s.account_id = item.account_id AND s.message_id = item.message_id
                          AND s.remind_at IS NOT NULL AND s.reminded_at = occurred);
                    written := written + (CASE WHEN FOUND THEN 1 ELSE 0 END);
                END LOOP;
                PERFORM set_config('app.org_id', previous, true); -- nosemgrep
                RETURN written;
            END
            $fn$;

            REVOKE ALL ON FUNCTION messaging.enqueue_reminder_due(uuid[], uuid[], uuid[], uuid[], timestamptz) FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION messaging.enqueue_reminder_due(uuid[], uuid[], uuid[], uuid[], timestamptz) TO {DatabaseRoles.Maintenance};
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("DROP FUNCTION messaging.enqueue_reminder_due(uuid[], uuid[], uuid[], uuid[], timestamptz);");
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.saved_items;
            """);
    }
}
