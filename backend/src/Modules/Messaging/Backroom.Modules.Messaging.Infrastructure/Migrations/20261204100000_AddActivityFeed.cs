using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 13 (docs/contracts/phase-2.md, flow 3 "Thread followers and the activity feed" and "Data"; docs/adr/0011): the personal
/// activity feed, the pending marks, the group-mention settings projection and the module's inbox. Every table is under row-level
/// security; none holds content, only ids, kinds and times.
/// <list type="bullet">
/// <item><c>activity (org_id, account_id, seq, kind, conversation_id, message_id, actor_account_id, created_at)</c>, primary key
/// <c>(org_id, account_id, seq)</c> (the contract names <c>(account_id, seq)</c>; the organization comes first because an account may belong
/// to several organizations of a cell and the cursor row below must not be shared between them, or its row-level security would refuse the
/// update of another organization's row). <c>activity_created_idx</c> serves the retention job, which runs as the maintenance role with
/// <c>SELECT</c> on the key and <c>created_at</c> and <c>DELETE</c>, never on <c>kind</c>, <c>conversation_id</c>, <c>message_id</c> or
/// <c>actor_account_id</c>. <c>activity_message_idx</c> finds a person's row for a message (an edit that adds a mention).</item>
/// <item><c>activity_cursors (org_id, account_id, last_seq)</c>: the lock that makes a feed's numbers follow commit order. Never deleted.</item>
/// <item><c>feed_pending (org_id, event_id, created_at)</c>: the sync flag's source; <c>feed_pending_created_idx</c> answers "is there one
/// created before this request" for the organization.</item>
/// <item><c>mention_settings (org_id, account_id, conversation_id, ignore_group_mentions, version)</c>: a null conversation is the account
/// default (one row per account through <c>NULLS NOT DISTINCT</c>).</item>
/// <item><c>thread_followers_thread_idx</c>: the followers of a thread, which step 12 left for the feed writer.</item>
/// </list>
/// The inbox makes the writer idempotent per event id.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261204100000_AddActivityFeed")]
internal sealed class AddActivityFeed : Migration
{
    private static readonly string[] s_activitySelect = ["org_id", "account_id", "seq", "created_at"];
    private static readonly string[] s_activityUpdate = ["created_at"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.activity (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                seq bigint NOT NULL CHECK (seq > 0),
                kind text NOT NULL CHECK (kind IN (
                    'mention', 'group_mention', 'quoted_reply', 'thread_reply', 'dm_message', 'added', 'removed',
                    'reminder_due', 'scheduled_failed', 'invitation_accepted')),
                conversation_id uuid,
                message_id uuid,
                actor_account_id uuid NOT NULL,
                created_at timestamptz NOT NULL,
                PRIMARY KEY (org_id, account_id, seq));

            CREATE INDEX activity_created_idx ON messaging.activity (created_at);
            CREATE INDEX activity_message_idx ON messaging.activity (org_id, account_id, message_id) WHERE message_id IS NOT NULL;

            CREATE TABLE messaging.activity_cursors (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                last_seq bigint NOT NULL CHECK (last_seq >= 0),
                PRIMARY KEY (org_id, account_id));

            CREATE TABLE messaging.feed_pending (
                org_id uuid NOT NULL,
                event_id uuid NOT NULL,
                created_at timestamptz NOT NULL,
                PRIMARY KEY (org_id, event_id));

            CREATE INDEX feed_pending_created_idx ON messaging.feed_pending (org_id, created_at);

            CREATE TABLE messaging.mention_settings (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                conversation_id uuid,
                ignore_group_mentions boolean NOT NULL,
                version bigint NOT NULL CHECK (version > 0));

            CREATE UNIQUE INDEX mention_settings_key ON messaging.mention_settings (org_id, account_id, conversation_id) NULLS NOT DISTINCT;

            CREATE INDEX thread_followers_thread_idx ON messaging.thread_followers (org_id, thread_id, account_id) WHERE NOT unfollowed;
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "activity");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "activity_cursors");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "feed_pending");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "mention_settings");
        migrationBuilder.CreateInboxTable(MessagingDbContext.Schema);

        // The retention job (docs/adr/0010): bounded batches over activity_created_idx. No cascades.
        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "activity", s_activitySelect, s_activityUpdate);
        migrationBuilder.GrantMaintenanceDelete(MessagingDbContext.Schema, "activity");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.RevokeMaintenanceGrants(MessagingDbContext.Schema, "activity");
        migrationBuilder.Sql($"""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX messaging.thread_followers_thread_idx;
            DROP TABLE messaging.mention_settings;
            DROP TABLE messaging.feed_pending;
            DROP TABLE messaging.activity_cursors;
            DROP TABLE messaging.activity;
            DROP TABLE messaging.inbox;
            """);
    }
}
