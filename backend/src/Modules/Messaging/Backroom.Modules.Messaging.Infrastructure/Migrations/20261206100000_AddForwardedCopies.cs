using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 16 (docs/contracts/phase-2.md, "Server details (step 16)"): forwarded copies.
/// <list type="bullet">
/// <item><c>messages.forward_of_message_id</c>: the original of a copy (a forward of a forward stores the original's id). A copy stores no content of
/// the original; reads take it from the original, so an edit and the delete show in every copy. <c>forward_note_blocks</c> holds the note's blocks, and
/// the copy's own <c>text</c> is the note's derived text (null without a note); <c>blocks</c> stays null.</item>
/// <item>The tombstone check now allows a live copy without <c>blocks</c>, and without <c>text</c> exactly when it has no note. A copy is a plain
/// <c>text</c> message that quotes nothing; a note belongs to a live copy only (a delete erases it with the rest).</item>
/// <item><c>messages_forward_idx</c> (partial, live copies of an original, in the order of their conversation locks): the cap of 100 live copies and the
/// worker's refresh of the copies of a changed original.</item>
/// </list>
/// The constraints are added under the migration's lock and scan the table, which is fine only before the first release (afterwards: <c>NOT VALID</c>, then
/// <c>VALIDATE</c> in a separate migration), like the earlier steps.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261206100000_AddForwardedCopies")]
internal sealed class AddForwardedCopies : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE messaging.messages
                ADD COLUMN forward_of_message_id uuid,
                ADD COLUMN forward_note_blocks jsonb,
                ADD CONSTRAINT messages_forward_check CHECK (
                    forward_of_message_id IS NULL
                    OR (kind = 'text' AND forward_of_message_id <> id AND reply_to_message_id IS NULL AND blocks IS NULL)),
                ADD CONSTRAINT messages_forward_note_check CHECK (
                    forward_note_blocks IS NULL
                    OR (forward_of_message_id IS NOT NULL AND deleted_at IS NULL AND jsonb_typeof(forward_note_blocks) = 'array'));

            ALTER TABLE messaging.messages DROP CONSTRAINT messages_tombstone_check;
            ALTER TABLE messaging.messages ADD CONSTRAINT messages_tombstone_check CHECK (
                (deleted_at IS NULL AND kind <> 'thread_broadcast' AND forward_of_message_id IS NULL AND text IS NOT NULL AND blocks IS NOT NULL)
                OR (deleted_at IS NULL AND kind = 'thread_broadcast' AND text IS NULL AND blocks IS NULL)
                OR (deleted_at IS NULL AND forward_of_message_id IS NOT NULL AND blocks IS NULL AND (text IS NULL) = (forward_note_blocks IS NULL))
                OR (deleted_at IS NOT NULL AND text IS NULL AND blocks IS NULL));

            CREATE INDEX messages_forward_idx ON messaging.messages (org_id, forward_of_message_id, conversation_id, id)
                WHERE forward_of_message_id IS NOT NULL AND deleted_at IS NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX messaging.messages_forward_idx;
            ALTER TABLE messaging.messages DROP CONSTRAINT messages_tombstone_check;
            ALTER TABLE messaging.messages ADD CONSTRAINT messages_tombstone_check CHECK (
                (deleted_at IS NULL AND kind <> 'thread_broadcast' AND text IS NOT NULL AND blocks IS NOT NULL)
                OR (deleted_at IS NULL AND kind = 'thread_broadcast' AND text IS NULL AND blocks IS NULL)
                OR (deleted_at IS NOT NULL AND text IS NULL AND blocks IS NULL));
            ALTER TABLE messaging.messages
                DROP CONSTRAINT messages_forward_note_check,
                DROP CONSTRAINT messages_forward_check,
                DROP COLUMN forward_note_blocks,
                DROP COLUMN forward_of_message_id;
            """);
    }
}
