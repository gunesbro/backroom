using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 11 (docs/contracts/phase-2.md, flow 3 "Read state" and "Data"; docs/adr/0011, "Read state on the server"):
/// <c>messaging.read_states</c> and the index for unread counts.
/// <list type="bullet">
/// <item><c>read_states</c>: one row per account and conversation, primary key <c>(account_id, conversation_id)</c> (a personal table: the
/// account first). <c>seen_seq</c> never moves back (checked by the code, not by a trigger). No row means "read up to where the membership
/// started" (<c>joined_seq</c>), so joining writes nothing.</item>
/// <item><c>read_states_seen_idx (conversation_id, seen_seq) INCLUDE (account_id, org_id)</c>: the seen count of a channel message and the
/// seen list of a DM message, index-only (row-level security reads <c>org_id</c>).</item>
/// <item><c>messages_unread_idx (conversation_id, seq) INCLUDE (author_account_id, org_id) WHERE deleted_at IS NULL</c>: the partial index
/// of ADR 0011 for unread counts (rows after the read position that are not deleted and not the person's own, capped at 100) and the
/// authors of a newly seen range, both index-only. It is built under the migration's lock, which is fine only before the first release
/// (afterwards an index on <c>messages</c> is built <c>CONCURRENTLY</c> outside a transaction).</item>
/// <item>The foreign key to <c>conversations (org_id, id)</c> like <c>conversation_members</c>.</item>
/// </list>
/// New and empty: no data step.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261201100000_AddReadStates")]
internal sealed class AddReadStates : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.read_states (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                conversation_id uuid NOT NULL,
                last_read_seq bigint NOT NULL CHECK (last_read_seq >= 0),
                seen_seq bigint NOT NULL CHECK (seen_seq >= 0),
                version bigint NOT NULL CHECK (version >= 0),
                updated_at timestamptz NOT NULL,
                PRIMARY KEY (account_id, conversation_id),
                FOREIGN KEY (org_id, conversation_id) REFERENCES messaging.conversations (org_id, id));

            CREATE INDEX read_states_seen_idx ON messaging.read_states (conversation_id, seen_seq) INCLUDE (account_id, org_id);

            CREATE INDEX messages_unread_idx ON messaging.messages (conversation_id, seq) INCLUDE (author_account_id, org_id)
                WHERE deleted_at IS NULL;
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "read_states");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX messaging.messages_unread_idx;
            DROP TABLE messaging.read_states;
            """);
    }
}
