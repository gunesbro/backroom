using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 18 (docs/contracts/phase-2.md, "Server details (step 18, scheduled messages and off-hours)"): a person's scheduled messages. Personal data and
/// content: the table is under row-level security and every statement of the application also names the account. New and empty: no data step.
/// <list type="bullet">
/// <item><c>scheduled_messages</c>: primary key <c>(org_id, id)</c>; exactly one of <c>text</c> (a plain send) and <c>blocks</c> (a rich text send, canonical block array);
/// <c>status</c> is <c>pending</c> or <c>failed</c> (a sent or deleted draft leaves no row: the content goes with it); a failed one keeps its reason code and <c>failed_at</c>
/// and is deleted 7 days later. <c>claimed_until</c> and <c>attempts</c> belong to the dispatch job's lease: a due row is claimed for five minutes, and an event that
/// never leads to a send makes it due again, until the attempts run out (then it fails as <c>delivery_failed</c>).</item>
/// <item>Indexes: <c>scheduled_messages_due_idx</c> (partial, pending rows by <c>send_at</c>) for the dispatch job; <c>scheduled_messages_account_idx</c>
/// <c>(org_id, account_id, send_at, id)</c> for the author's list and the pending count; <c>scheduled_messages_failed_idx</c> (partial) for the retention job.</item>
/// <item>The maintenance role (ADR 0010) reads and updates only state and time columns (never <c>text</c>, <c>blocks</c>, a conversation or an author), deletes rows,
/// and may insert into <c>messaging.outbox</c>: the dispatch job claims due rows and writes <c>messaging.scheduled-message-due.v1</c> (ids only) in the same
/// transaction; the send itself runs in the consumer, in the organization's context, as the author.</item>
/// </list>
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261208120000_AddScheduledMessages")]
internal sealed class AddScheduledMessages : Migration
{
    private static readonly string[] s_select = ["org_id", "id", "status", "send_at", "claimed_until", "attempts", "failure_code", "failed_at"];
    private static readonly string[] s_update = ["status", "failure_code", "failed_at", "claimed_until", "attempts"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.scheduled_messages (
                org_id uuid NOT NULL,
                id uuid NOT NULL,
                account_id uuid NOT NULL,
                conversation_id uuid NOT NULL,
                thread_root_message_id uuid,
                reply_to_message_id uuid,
                also_send_to_channel boolean NOT NULL DEFAULT false,
                text text CHECK (char_length(text) BETWEEN 1 AND 4000),
                blocks jsonb CHECK (jsonb_typeof(blocks) = 'array'),
                send_at timestamptz NOT NULL,
                status text NOT NULL DEFAULT 'pending' CHECK (status IN ('pending', 'failed')),
                failure_code text CHECK (char_length(failure_code) BETWEEN 1 AND 100),
                failed_at timestamptz,
                claimed_until timestamptz,
                attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
                created_at timestamptz NOT NULL,
                updated_at timestamptz NOT NULL,
                PRIMARY KEY (org_id, id),
                FOREIGN KEY (org_id, conversation_id) REFERENCES messaging.conversations (org_id, id),
                CHECK ((text IS NULL) <> (blocks IS NULL)),
                CHECK (NOT (thread_root_message_id IS NOT NULL AND reply_to_message_id IS NOT NULL)),
                CHECK (NOT also_send_to_channel OR thread_root_message_id IS NOT NULL),
                CHECK ((status = 'failed') = (failure_code IS NOT NULL AND failed_at IS NOT NULL)));

            CREATE INDEX scheduled_messages_due_idx ON messaging.scheduled_messages (send_at) WHERE status = 'pending';
            CREATE INDEX scheduled_messages_account_idx ON messaging.scheduled_messages (org_id, account_id, send_at, id);
            CREATE INDEX scheduled_messages_failed_idx ON messaging.scheduled_messages (failed_at) WHERE status = 'failed';
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "scheduled_messages");

        // The dispatch job and the retention job (ADR 0010): state and time columns only, whole-row deletes for failed drafts (no cascades: nothing references the table).
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "scheduled_messages", s_select, s_update);
        migrationBuilder.GrantMaintenanceDelete(MessagingDbContext.Schema, "scheduled_messages");
        migrationBuilder.Sql(
            $"GRANT INSERT (id, org_id, event_type, payload, trace_parent, trace_state, occurred_at) ON messaging.outbox TO {DatabaseRoles.Maintenance};");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql($"REVOKE INSERT (id, org_id, event_type, payload, trace_parent, trace_state, occurred_at) ON messaging.outbox FROM {DatabaseRoles.Maintenance};");
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.scheduled_messages;
            """);
    }
}
