using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 19 (docs/contracts/phase-2.md, flow 4 "Polls" and "Server details (step 19, polls)"): <c>messaging.polls</c>, <c>poll_options</c> and
/// <c>poll_votes</c>. A poll is a message of kind <c>poll</c>; its question is the message's text.
/// <list type="bullet">
/// <item><c>polls</c>: one row per poll, primary key <c>(message_id)</c>. <c>closes_at</c> stays null when the creator gave no end time (the closing job
/// applies <c>created_at</c> + 30 days later); <c>voter_count</c> is the number of people who voted (a person once, however many options), kept on each
/// vote because anonymous polls lose their vote rows at close. <c>polls_open_idx</c> (partial, open polls by <c>(closes_at, created_at)</c>) serves the
/// closing job.</item>
/// <item><c>poll_options</c>: primary key <c>(message_id, option_id)</c>, at most 10 per poll; <c>vote_count</c> is maintained on each vote and stays
/// when an anonymous poll's vote rows are deleted.</item>
/// <item><c>poll_votes</c>: one row per person and chosen option, primary key <c>(message_id, account_id, option_id)</c> (the person's own choice is a key
/// prefix); <c>poll_votes_option_idx</c> serves the voter list of an option (newest first, keyset). Anonymous polls: rows deleted at close; every poll: rows
/// deleted with the message.</item>
/// <item>The foreign keys to <c>messages (id)</c> are single-column like <c>pins</c>; a message delete keeps the message row, so the delete statement erases
/// the three tables itself. <c>poll_options</c> and <c>poll_votes</c> reference their parent without cascades (everything is erased by explicit statements,
/// which a data-modifying CTE does in one go).</item>
/// <item>No maintenance-role grants yet: the closing job comes with the next change.</item>
/// </list>
/// New and empty: no data step.
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261209100000_AddPolls")]
internal sealed class AddPolls : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.polls (
                org_id uuid NOT NULL,
                message_id uuid NOT NULL PRIMARY KEY,
                question text NOT NULL,
                multiple boolean NOT NULL,
                anonymous boolean NOT NULL,
                results_visibility text NOT NULL CHECK (results_visibility IN ('always', 'after_voting', 'after_closing')),
                voter_count integer NOT NULL DEFAULT 0 CHECK (voter_count >= 0),
                created_at timestamptz NOT NULL,
                closes_at timestamptz,
                closed_at timestamptz,
                FOREIGN KEY (message_id) REFERENCES messaging.messages (id));

            CREATE INDEX polls_open_idx ON messaging.polls (closes_at, created_at) WHERE closed_at IS NULL;

            CREATE TABLE messaging.poll_options (
                org_id uuid NOT NULL,
                message_id uuid NOT NULL,
                option_id integer NOT NULL CHECK (option_id BETWEEN 1 AND 10),
                position integer NOT NULL CHECK (position BETWEEN 1 AND 10),
                text text NOT NULL,
                vote_count integer NOT NULL DEFAULT 0 CHECK (vote_count >= 0),
                PRIMARY KEY (message_id, option_id),
                FOREIGN KEY (message_id) REFERENCES messaging.polls (message_id));

            CREATE TABLE messaging.poll_votes (
                org_id uuid NOT NULL,
                message_id uuid NOT NULL,
                account_id uuid NOT NULL,
                option_id integer NOT NULL,
                created_at timestamptz NOT NULL,
                PRIMARY KEY (message_id, account_id, option_id),
                FOREIGN KEY (message_id, option_id) REFERENCES messaging.poll_options (message_id, option_id));

            CREATE INDEX poll_votes_option_idx ON messaging.poll_votes (message_id, option_id, created_at DESC, account_id DESC);
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "polls");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "poll_options");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "poll_votes");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.poll_votes;
            DROP TABLE messaging.poll_options;
            DROP TABLE messaging.polls;
            """);
    }
}
