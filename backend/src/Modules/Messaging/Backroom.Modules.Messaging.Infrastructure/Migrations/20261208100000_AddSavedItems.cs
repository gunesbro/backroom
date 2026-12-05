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
/// <c>reminded_at</c>, and may insert the columns of an outbox row (the <c>messaging.reminder-due.v1</c> event, ids only); it reads no content
/// and no access data. The read-access check happens in the consumer, in the organization's own context.</item>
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

        // It writes the event it claims a row for into the outbox, as the application role does (ids only). Insert only: no read, no update.
        migrationBuilder.Sql(
            $"GRANT INSERT (id, org_id, event_type, payload, occurred_at) ON messaging.outbox TO {DatabaseRoles.Maintenance};");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql($"REVOKE ALL ON messaging.outbox FROM {DatabaseRoles.Maintenance};");
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.saved_items;
            """);
    }
}
