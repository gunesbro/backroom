using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 20 part B (docs/contracts/phase-2.md, flow 12 "Visible from and the boundary" and "Data"): the <c>(conversation_id, created_at)</c> index
/// of the boundary probe. <c>messages_conversation_created_idx (conversation_id, created_at) INCLUDE (seq, org_id)</c>: the probe reads the first rows at or
/// after the visible-from moment (at most 32) index-only (<c>org_id</c> for row-level security, <c>seq</c> for the boundary number). Reads never filter by
/// <c>created_at</c>; only the probe uses it. Built under the migration's lock, which is fine only before the first release (afterwards an index on
/// <c>messages</c> is built <c>CONCURRENTLY</c> outside a transaction). No table and no data step.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261211100000_AddHistoryBoundaryIndex")]
internal sealed class AddHistoryBoundaryIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE INDEX messages_conversation_created_idx ON messaging.messages (conversation_id, created_at) INCLUDE (seq, org_id);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX messaging.messages_conversation_created_idx;
            """);
    }
}
