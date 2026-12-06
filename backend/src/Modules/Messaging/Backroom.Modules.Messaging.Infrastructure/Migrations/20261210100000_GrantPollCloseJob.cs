using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 19 (docs/contracts/phase-2.md, flow 4 "Polls", "Closing job"; docs/adr/0010): what the closing job <c>messaging.poll-close</c> needs, as the
/// maintenance role. Column grants only; no content column (question, option text, message text) is readable.
/// <list type="bullet">
/// <item><c>polls</c>: <c>SELECT (org_id, message_id, anonymous, closes_at, created_at, closed_at)</c> and <c>UPDATE (closed_at)</c>.</item>
/// <item><c>poll_votes</c>: <c>SELECT (org_id, message_id)</c> and <c>DELETE</c> (the vote rows of an anonymous poll). <c>FOR UPDATE</c> and <c>DELETE</c> need no
/// more (the poll row is what is locked); <c>poll_votes</c> has no dependants and no cascade.</item>
/// <item><c>messages</c>: <c>SELECT (id, org_id, conversation_id, version_seq)</c> and <c>UPDATE (version_seq)</c>. <c>conversations</c>:
/// <c>SELECT (id, org_id, change_seq)</c> and <c>UPDATE (change_seq)</c> (the change number the close takes, as ADR 0012 describes).</item>
/// <item>The event goes through <c>messaging.enqueue_poll_closed</c>, a <c>SECURITY DEFINER</c> function, not an <c>INSERT</c> grant on <c>messaging.outbox</c>
/// (a deviation from the contract's first wording, as in the step 18 jobs): the outbox is under forced row-level security, which applies to the definer too, so
/// each row is written in its own organization's context; and the role could otherwise forge any event of any type for any organization. The function
/// hard-codes the type <c>messaging.poll-closed.v1</c>, builds the ids-only payload and writes a row only for a poll that is closed whose message carries exactly the given number
/// and conversation, so ids that are not such a close write nothing. Replaying the function (the role is trusted to call it only for polls it closed) can at most write a duplicate ids-only event for a close that already happened, whose consumer only publishes a live <c>PollChanged</c> that clients treat as a refetch hint; it cannot forge another type, organization or content.</item>
/// </list>
/// No data step: the grants and the function create no rows.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261210100000_GrantPollCloseJob")]
internal sealed class GrantPollCloseJob : Migration
{
    private static readonly string[] s_pollsSelect = ["org_id", "message_id", "anonymous", "closes_at", "created_at", "closed_at"];
    private static readonly string[] s_pollsUpdate = ["closed_at"];
    private static readonly string[] s_votesSelect = ["org_id", "message_id"];

    private static readonly string[] s_noColumns = [];
    private static readonly string[] s_messagesSelect = ["id", "org_id", "conversation_id", "version_seq"];
    private static readonly string[] s_messagesUpdate = ["version_seq"];
    private static readonly string[] s_conversationsSelect = ["id", "org_id", "change_seq"];
    private static readonly string[] s_conversationsUpdate = ["change_seq"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "polls", s_pollsSelect, s_pollsUpdate);
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "poll_votes", s_votesSelect, s_noColumns);
        migrationBuilder.GrantMaintenanceDelete(MessagingDbContext.Schema, "poll_votes");
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "messages", s_messagesSelect, s_messagesUpdate);
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "conversations", s_conversationsSelect, s_conversationsUpdate);

        // The only way the role writes the outbox (see above). The payload is JSON in snake_case, as IntegrationEventSerializer writes PollClosed.
        migrationBuilder.Sql($"""
            CREATE FUNCTION messaging.enqueue_poll_closed(
                event_ids uuid[], org_ids uuid[], conversation_ids uuid[], message_ids uuid[], version_seqs bigint[], occurred timestamptz)
            RETURNS integer
            LANGUAGE plpgsql
            SECURITY DEFINER
            SET search_path = pg_catalog, pg_temp
            AS $fn$
            DECLARE
                written integer := 0;
                previous text;
                item record;
            BEGIN
                IF event_ids IS NULL OR org_ids IS NULL OR conversation_ids IS NULL OR message_ids IS NULL OR version_seqs IS NULL OR occurred IS NULL
                    OR cardinality(event_ids) > 1000
                    OR cardinality(event_ids) <> cardinality(org_ids)
                    OR cardinality(event_ids) <> cardinality(conversation_ids)
                    OR cardinality(event_ids) <> cardinality(message_ids)
                    OR cardinality(event_ids) <> cardinality(version_seqs)
                    OR array_position(event_ids, NULL) IS NOT NULL OR array_position(org_ids, NULL) IS NOT NULL
                    OR array_position(conversation_ids, NULL) IS NOT NULL OR array_position(message_ids, NULL) IS NOT NULL
                    OR array_position(version_seqs, NULL) IS NOT NULL THEN
                    RAISE EXCEPTION 'invalid poll close batch' USING ERRCODE = '22023';
                END IF;

                -- The outbox, polls and messages are under forced row-level security, which applies to this function's owner too: each row is handled in
                -- its own organization's context, and the caller's setting is put back. A row is written only for a closed poll whose message carries
                -- exactly the given conversation and number.
                -- The definer sets the organization per row, transaction-locally, and restores it (ADR 0010); hence nosemgrep below.
                previous := coalesce(current_setting('app.org_id', true), ''); -- nosemgrep
                FOR item IN
                    SELECT t.id, t.org_id, t.conversation_id, t.message_id, t.version_seq
                    FROM unnest(event_ids, org_ids, conversation_ids, message_ids, version_seqs) AS t(id, org_id, conversation_id, message_id, version_seq)
                LOOP
                    PERFORM set_config('app.org_id', item.org_id::text, true); -- nosemgrep
                    INSERT INTO messaging.outbox (id, org_id, event_type, payload, occurred_at)
                    SELECT item.id, item.org_id, 'messaging.poll-closed.v1',
                        convert_to(jsonb_build_object(
                            'event_id', item.id, 'org_id', item.org_id,
                            'occurred_at', to_char(occurred AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
                            'conversation_id', item.conversation_id, 'message_id', item.message_id, 'version_seq', item.version_seq)::text, 'UTF8'),
                        occurred
                    WHERE EXISTS (
                        SELECT 1 FROM messaging.polls p
                        JOIN messaging.messages m ON m.id = p.message_id
                        WHERE p.org_id = item.org_id AND p.message_id = item.message_id AND p.closed_at IS NOT NULL
                          AND m.conversation_id = item.conversation_id AND m.version_seq = item.version_seq);
                    written := written + (CASE WHEN FOUND THEN 1 ELSE 0 END);
                END LOOP;
                PERFORM set_config('app.org_id', previous, true); -- nosemgrep
                RETURN written;
            END
            $fn$;

            REVOKE ALL ON FUNCTION messaging.enqueue_poll_closed(uuid[], uuid[], uuid[], uuid[], bigint[], timestamptz) FROM PUBLIC;
            GRANT EXECUTE ON FUNCTION messaging.enqueue_poll_closed(uuid[], uuid[], uuid[], uuid[], bigint[], timestamptz) TO {DatabaseRoles.Maintenance};
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("DROP FUNCTION messaging.enqueue_poll_closed(uuid[], uuid[], uuid[], uuid[], bigint[], timestamptz);");
        migrationBuilder.RevokeMaintenanceGrants(MessagingDbContext.Schema, "polls");
        migrationBuilder.RevokeMaintenanceGrants(MessagingDbContext.Schema, "poll_votes");
        migrationBuilder.RevokeMaintenanceGrants(MessagingDbContext.Schema, "messages");
        migrationBuilder.RevokeMaintenanceGrants(MessagingDbContext.Schema, "conversations");
    }
}
