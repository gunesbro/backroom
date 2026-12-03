using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 14 (docs/contracts/phase-2.md, "Server details (step 14)"): the snapshot's open mentions read a person's newest mentions
/// (<c>message_mentions</c> had only the primary key <c>(message_id, account_id)</c>). Message ids are UUIDv7, so id order is time order, and the
/// walk stops at its limit. The table is small and the migration runs before the first release: the index is built under the migration's lock.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261205100000_AddMentionsAccountIndex")]
internal sealed class AddMentionsAccountIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE INDEX message_mentions_account_idx ON messaging.message_mentions (org_id, account_id, message_id DESC);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("DROP INDEX messaging.message_mentions_account_idx;");
    }
}
