using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 8 (docs/contracts/phase-2.md, flow 1 "DMs" and "Group DMs", "Data"): the unique key that lets the same people open the same DM
/// or group DM again.
/// <list type="bullet">
/// <item><c>conversations.pair_key</c>: the kind and a SHA-256 of the sorted participant account ids, set for a <c>dm</c> and for a
/// <c>group_dm</c> while nobody has left it, cleared when a group DM's member leaves and when it is converted. It is a hash, never a list
/// of people. A check keeps it off every other kind.</item>
/// <item><c>conversations_pair_key_idx</c> (unique, partial): one open DM per pair and one unchanged group per set of people; two requests
/// that open the same one at the same time create one conversation (the insert conflicts and reads the winner).</item>
/// <item><c>conversations_dm_creator_idx</c>: the hourly brake of new DMs and group DMs, counted from the stored rows like the channel
/// brake (<c>conversations_creator_idx</c>).</item>
/// </list>
/// No data step: no DM exists before this step. The indexes are built under the migration's lock, which is fine only before the first release.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261203100000_AddDirectMessages")]
internal sealed class AddDirectMessages : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE messaging.conversations
                ADD COLUMN pair_key text,
                ADD CONSTRAINT conversations_pair_key_check CHECK (pair_key IS NULL OR kind IN ('dm', 'group_dm'));

            CREATE UNIQUE INDEX conversations_pair_key_idx ON messaging.conversations (org_id, pair_key)
                WHERE pair_key IS NOT NULL;

            CREATE INDEX conversations_dm_creator_idx ON messaging.conversations (org_id, created_by, created_at)
                WHERE kind IN ('dm', 'group_dm');
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX messaging.conversations_dm_creator_idx;
            DROP INDEX messaging.conversations_pair_key_idx;
            ALTER TABLE messaging.conversations
                DROP CONSTRAINT conversations_pair_key_check,
                DROP COLUMN pair_key;
            """);
    }
}
