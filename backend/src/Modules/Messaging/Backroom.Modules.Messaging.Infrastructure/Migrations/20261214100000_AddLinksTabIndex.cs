using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 25 (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): the index of the Links tab. <c>message_links_conversation_idx (conversation_id,
/// created_at DESC, message_id DESC, position)</c> is the tab's order exactly (newest message first, a message's links in their order), so a page is a short walk of the
/// index from the cursor. The statement takes the lock of <c>CREATE INDEX</c> (it blocks writes to <c>message_links</c> while it builds), bounded by the lock timeout; that
/// is fine only before the first release (afterwards the index is built <c>CONCURRENTLY</c> in a migration that suppresses its transaction). No table and no data step.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261214100000_AddLinksTabIndex")]
internal sealed class AddLinksTabIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE INDEX message_links_conversation_idx ON messaging.message_links (conversation_id, created_at DESC, message_id DESC, position);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX messaging.message_links_conversation_idx;
            """);
    }
}
