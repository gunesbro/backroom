using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 12 (docs/contracts/phase-2.md, flow 1 "Threads", flow 3 "Thread followers and the activity feed" and "Data"; docs/adr/0011):
/// threads, their summary on the root, "also send to channel" rows and <c>messaging.thread_followers</c>.
/// <list type="bullet">
/// <item><c>conversations.parent_conversation_id</c> and <c>root_message_id</c>: set exactly for kind <c>thread</c>. A thread has no
/// members: read access is the parent's. <c>conversations_thread_root_idx</c> (unique) makes a root have at most one thread, so two first
/// replies that race create one thread. The parent is a conversation of the same organization (foreign key on <c>(org_id, id)</c>).</item>
/// <item><c>messages.kind</c> (<c>text</c>, <c>poll</c>, <c>thread_broadcast</c>; existing rows are <c>text</c> through the constant
/// default, which needs no rewrite), and on a root <c>thread_id</c>, <c>reply_count</c> and <c>last_reply_at</c>, written in the reply's
/// transaction under the parent's row lock.</item>
/// <item>A <c>thread_broadcast</c> row ("Kanala da gönder") is a reference to its reply (<c>broadcast_of_message_id</c>): it stores no
/// text and no blocks of its own, its content is the reply's, read at read time. <c>messages_broadcast_of_idx</c> (unique, partial) finds
/// the one row of a reply when the reply changes. The tombstone check now allows a live reference row without content.</item>
/// <item><c>thread_followers (org_id, account_id, thread_id, unfollowed, updated_at)</c>: a personal table, primary key
/// <c>(account_id, thread_id)</c> (the account first, which also serves the person's followed threads). <c>unfollowed</c> keeps an explicit
/// "stop following" so automatic follows (root author, mentions) do not undo it. No index by thread yet: the feed writer (step 13) adds
/// the one it reads.</item>
/// </list>
/// The check constraints on <c>messages</c> are added under the migration's lock and scan the table, which is fine only before the first
/// release (afterwards: <c>NOT VALID</c>, then <c>VALIDATE</c> in a separate migration), like the indexes of earlier steps.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261202100000_AddThreads")]
internal sealed class AddThreads : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE messaging.conversations
                ADD COLUMN parent_conversation_id uuid,
                ADD COLUMN root_message_id uuid,
                ADD CONSTRAINT conversations_thread_check CHECK (
                    (kind = 'thread') = (parent_conversation_id IS NOT NULL)
                    AND (parent_conversation_id IS NULL) = (root_message_id IS NULL)),
                ADD CONSTRAINT conversations_parent_fkey FOREIGN KEY (org_id, parent_conversation_id)
                    REFERENCES messaging.conversations (org_id, id);

            CREATE UNIQUE INDEX conversations_thread_root_idx ON messaging.conversations (parent_conversation_id, root_message_id)
                WHERE parent_conversation_id IS NOT NULL;

            ALTER TABLE messaging.messages
                ADD COLUMN kind text NOT NULL DEFAULT 'text'
                    CONSTRAINT messages_kind_check CHECK (kind IN ('text', 'poll', 'thread_broadcast')),
                ADD COLUMN thread_id uuid,
                ADD COLUMN reply_count integer NOT NULL DEFAULT 0 CONSTRAINT messages_reply_count_check CHECK (reply_count >= 0),
                ADD COLUMN last_reply_at timestamptz,
                ADD COLUMN broadcast_of_message_id uuid,
                ADD CONSTRAINT messages_broadcast_check CHECK ((kind = 'thread_broadcast') = (broadcast_of_message_id IS NOT NULL)),
                ADD CONSTRAINT messages_thread_summary_check CHECK (
                    (thread_id IS NULL AND reply_count = 0 AND last_reply_at IS NULL)
                    OR (thread_id IS NOT NULL AND kind = 'text'));

            ALTER TABLE messaging.messages DROP CONSTRAINT messages_tombstone_check;
            ALTER TABLE messaging.messages ADD CONSTRAINT messages_tombstone_check CHECK (
                (deleted_at IS NULL AND kind <> 'thread_broadcast' AND text IS NOT NULL AND blocks IS NOT NULL)
                OR (deleted_at IS NULL AND kind = 'thread_broadcast' AND text IS NULL AND blocks IS NULL)
                OR (deleted_at IS NOT NULL AND text IS NULL AND blocks IS NULL));

            CREATE UNIQUE INDEX messages_broadcast_of_idx ON messaging.messages (broadcast_of_message_id)
                WHERE broadcast_of_message_id IS NOT NULL;

            CREATE TABLE messaging.thread_followers (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                thread_id uuid NOT NULL,
                unfollowed boolean NOT NULL,
                updated_at timestamptz NOT NULL,
                PRIMARY KEY (account_id, thread_id),
                FOREIGN KEY (org_id, thread_id) REFERENCES messaging.conversations (org_id, id));
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "thread_followers");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.thread_followers;
            DROP INDEX messaging.messages_broadcast_of_idx;
            ALTER TABLE messaging.messages DROP CONSTRAINT messages_tombstone_check;
            ALTER TABLE messaging.messages ADD CONSTRAINT messages_tombstone_check
                CHECK ((deleted_at IS NULL AND text IS NOT NULL AND blocks IS NOT NULL) OR (deleted_at IS NOT NULL AND text IS NULL AND blocks IS NULL));
            ALTER TABLE messaging.messages
                DROP CONSTRAINT messages_thread_summary_check,
                DROP CONSTRAINT messages_broadcast_check,
                DROP COLUMN broadcast_of_message_id,
                DROP COLUMN last_reply_at,
                DROP COLUMN reply_count,
                DROP COLUMN thread_id,
                DROP COLUMN kind;
            DROP INDEX messaging.conversations_thread_root_idx;
            ALTER TABLE messaging.conversations
                DROP CONSTRAINT conversations_parent_fkey,
                DROP CONSTRAINT conversations_thread_check,
                DROP COLUMN root_message_id,
                DROP COLUMN parent_conversation_id;
            """);
    }
}
