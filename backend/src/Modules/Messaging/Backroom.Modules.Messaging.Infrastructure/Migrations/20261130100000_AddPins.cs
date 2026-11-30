using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 10 (docs/contracts/phase-2.md, flow 2 "Pins and saved messages" and "Data"): <c>messaging.pins</c>.
/// <list type="bullet">
/// <item>One row per pinned message: the primary key <c>(message_id)</c> makes a repeat one row and finds "is this message pinned" and the
/// row to remove. <c>conversation_id</c> is copied from the message so the 100-per-conversation limit and the list read one index.</item>
/// <item><c>pins_conversation_idx (conversation_id, pinned_at DESC, message_id DESC)</c> serves the Pinned tab (newest pin first, keyset
/// on the two last columns, at most 100 rows per conversation) and the count under the limit check.</item>
/// <item>The foreign key to <c>messages (id)</c> is single-column like <c>reactions</c> (<c>messages</c> has no <c>(org_id, id)</c> key; the
/// row's <c>org_id</c> must equal the organization in force, which row-level security checks on insert, and the message is found through
/// row-level security first). A delete keeps the message row (a tombstone), so <c>ON DELETE CASCADE</c> only serves a hard delete of an
/// organization's data; the delete statement erases the pins itself.</item>
/// </list>
/// New and empty: no data step.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261130100000_AddPins")]
internal sealed class AddPins : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.pins (
                org_id uuid NOT NULL,
                conversation_id uuid NOT NULL,
                message_id uuid NOT NULL PRIMARY KEY,
                pinned_by uuid NOT NULL,
                pinned_at timestamptz NOT NULL,
                FOREIGN KEY (message_id) REFERENCES messaging.messages (id) ON DELETE CASCADE);

            CREATE INDEX pins_conversation_idx ON messaging.pins (conversation_id, pinned_at DESC, message_id DESC);
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "pins");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.pins;
            """);
    }
}
