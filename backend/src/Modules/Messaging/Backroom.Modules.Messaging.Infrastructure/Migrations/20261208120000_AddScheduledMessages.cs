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
/// <c>(org_id, account_id, send_at, id)</c> for the author's list and the count of all drafts (at most 200 per person, so the count reads few rows);
/// <c>scheduled_messages_pending_idx</c> (partial, <c>(org_id, account_id)</c> of pending rows) for the pending count, which never walks failed rows; <c>scheduled_messages_failed_idx</c> (partial) for the retention job.</item>
/// <item>The maintenance role (ADR 0010) reads and updates only state and time columns (never <c>text</c>, <c>blocks</c>, a conversation or an author), deletes rows,
/// and has no privilege on <c>messaging.outbox</c>: the dispatch job claims due rows and calls <c>messaging.enqueue_scheduled_due</c> (<c>SECURITY DEFINER</c>,
/// search path pinned, <c>EXECUTE</c> for the maintenance role only), which writes <c>messaging.scheduled-message-due.v1</c> with an ids-only payload it builds itself, in the
/// same transaction; the send itself runs in the consumer, in the organization's context, as the author.</item>
/// </list>
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261208120000_AddScheduledMessages")]
internal sealed class AddScheduledMessages : Migration
{
    private static readonly string[] s_select = ["org_id", "id", "status", "send_at", "claimed_until", "attempts", "failure_code", "failed_at"];
    private static readonly string[] s_update = ["status", "failure_code", "failed_at", "claimed_until", "attempts"];

    // The only way the maintenance role writes the outbox (ADR 0010, "Later addition (Phase 2 step 18)"). The event type is fixed and the payload is built here from
    // ids, so the role cannot write any other event or any content. The function runs as its owner, which is subject to the forced row-level security of the outbox:
    // it sets the organization of each row transaction-locally and restores the previous value. A row is written only for a draft that exists in that organization and is in the state the
    // job has just put it in (pending with a live claim, or failed as delivery_failed at the call's time for a gave-up event); anything else is skipped, so a caller with EXECUTE cannot
    // enqueue events for arbitrary ids. It returns the number of rows written. At most 1,000 rows per call.
    private const string EnqueueFunctionSql = """
        CREATE FUNCTION messaging.enqueue_scheduled_due(p_event_ids uuid[], p_org_ids uuid[], p_scheduled_ids uuid[], p_gave_up boolean[], p_at timestamptz)
        RETURNS integer
        LANGUAGE plpgsql
        SECURITY DEFINER
        SET search_path = pg_catalog, pg_temp
        AS $fn$
        DECLARE
            n integer := coalesce(cardinality(p_event_ids), 0);
            written integer := 0;
            claimed boolean;
            -- The definer sets the organization per row, transaction-locally, and restores it (ADR 0010); hence nosemgrep below.
            previous text := current_setting('app.org_id', true); -- nosemgrep
        BEGIN
            IF n > 1000 OR n <> coalesce(cardinality(p_org_ids), 0) OR n <> coalesce(cardinality(p_scheduled_ids), 0) OR n <> coalesce(cardinality(p_gave_up), 0)
                OR p_at IS NULL THEN
                RAISE EXCEPTION 'invalid arguments';
            END IF;
            FOR i IN 1..n LOOP
                PERFORM pg_catalog.set_config('app.org_id', p_org_ids[i]::text, true); -- nosemgrep
                -- Only for a draft that exists in that organization (the owner sees it under the forced policy) and is in the state the job has just put it in: pending with a
                -- claim that outlasts this call, or, for a gave-up event, failed as delivery_failed at this very time. Anything else is skipped.
                IF coalesce(p_gave_up[i], false) THEN
                    claimed := EXISTS (SELECT 1 FROM messaging.scheduled_messages s WHERE s.org_id = p_org_ids[i] AND s.id = p_scheduled_ids[i]
                        AND s.status = 'failed' AND s.failure_code = 'delivery_failed' AND s.failed_at = p_at);
                ELSE
                    claimed := EXISTS (SELECT 1 FROM messaging.scheduled_messages s WHERE s.org_id = p_org_ids[i] AND s.id = p_scheduled_ids[i]
                        AND s.status = 'pending' AND s.claimed_until IS NOT NULL AND s.claimed_until > p_at);
                END IF;
                CONTINUE WHEN NOT claimed;
                INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at)
                VALUES (
                    p_event_ids[i], p_org_ids[i], 'messaging.scheduled-message-due.v1',
                    pg_catalog.convert_to(pg_catalog.jsonb_build_object(
                        'event_id', p_event_ids[i], 'org_id', p_org_ids[i], 'occurred_at', p_at, 'scheduled_id', p_scheduled_ids[i], 'gave_up', coalesce(p_gave_up[i], false))::text, 'UTF8'),
                    p_at);
                written := written + 1;
            END LOOP;
            PERFORM pg_catalog.set_config('app.org_id', coalesce(previous, ''), true); -- nosemgrep
            RETURN written;
        END
        $fn$;

        REVOKE ALL ON FUNCTION messaging.enqueue_scheduled_due(uuid[], uuid[], uuid[], boolean[], timestamptz) FROM PUBLIC;
        GRANT EXECUTE ON FUNCTION messaging.enqueue_scheduled_due(uuid[], uuid[], uuid[], boolean[], timestamptz) TO backroom_maintenance;
        """;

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
            CREATE INDEX scheduled_messages_pending_idx ON messaging.scheduled_messages (org_id, account_id) WHERE status = 'pending';
            CREATE INDEX scheduled_messages_failed_idx ON messaging.scheduled_messages (failed_at) WHERE status = 'failed';
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "scheduled_messages");

        // The dispatch job and the retention job (ADR 0010): state and time columns only, whole-row deletes for failed drafts (no cascades: nothing references the table).
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "scheduled_messages", s_select, s_update);
        migrationBuilder.GrantMaintenanceDelete(MessagingDbContext.Schema, "scheduled_messages");
        migrationBuilder.Sql(EnqueueFunctionSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("DROP FUNCTION messaging.enqueue_scheduled_due(uuid[], uuid[], uuid[], boolean[], timestamptz);");
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.scheduled_messages;
            """);
    }
}
