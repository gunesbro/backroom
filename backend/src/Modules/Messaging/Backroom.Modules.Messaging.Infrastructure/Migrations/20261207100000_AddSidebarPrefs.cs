using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 17 (docs/contracts/phase-2.md, "Server details (step 17)"): a person's own sidebar sections and conversation prefs. Personal
/// data: every statement also names the account, and both tables are under row-level security. New and empty: no data step.
/// <list type="bullet">
/// <item><c>sidebar_sections (org_id, account_id, id, kind, name, position, collapsed, show, sort, max_items)</c>, primary key <c>(org_id, account_id, id)</c>.
/// <c>kind</c> is <c>custom</c> (a personal section: a name of 1 to 80 characters) or <c>channels</c> / <c>dms</c> (the fixed sections' settings, no name,
/// one row per person through a partial unique index, created on the first change). <c>position</c> is a double so that a reorder is one update.</item>
/// <item><c>conversation_prefs (org_id, account_id, conversation_id, section_id, starred, hidden_until_seq, muted_until)</c>, primary key
/// <c>(org_id, account_id, conversation_id)</c>; <c>muted_until</c> may be <c>infinity</c> (until I unmute). No row means defaults. Foreign keys to the
/// conversation and, through the account, to the section (<c>section_id</c> is cleared by the section's delete, in its statement).</item>
/// </list>
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261207100000_AddSidebarPrefs")]
internal sealed class AddSidebarPrefs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.sidebar_sections (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                id uuid NOT NULL,
                kind text NOT NULL CHECK (kind IN ('custom', 'channels', 'dms')),
                name text,
                position double precision NOT NULL CHECK (position BETWEEN -1000000000 AND 1000000000),
                collapsed boolean NOT NULL DEFAULT false,
                show text NOT NULL DEFAULT 'all' CHECK (show IN ('all', 'unread')),
                sort text NOT NULL DEFAULT 'recent' CHECK (sort IN ('recent', 'name')),
                max_items integer CHECK (max_items IN (5, 10, 15, 20)),
                PRIMARY KEY (org_id, account_id, id),
                CHECK ((kind = 'custom' AND name IS NOT NULL AND char_length(name) BETWEEN 1 AND 320) OR (kind <> 'custom' AND name IS NULL)));

            CREATE UNIQUE INDEX sidebar_sections_builtin_idx ON messaging.sidebar_sections (org_id, account_id, kind) WHERE kind <> 'custom';

            CREATE TABLE messaging.conversation_prefs (
                org_id uuid NOT NULL,
                account_id uuid NOT NULL,
                conversation_id uuid NOT NULL,
                section_id uuid,
                starred boolean NOT NULL DEFAULT false,
                hidden_until_seq bigint CHECK (hidden_until_seq >= 0),
                muted_until timestamptz,
                PRIMARY KEY (org_id, account_id, conversation_id),
                FOREIGN KEY (org_id, conversation_id) REFERENCES messaging.conversations (org_id, id),
                FOREIGN KEY (org_id, account_id, section_id) REFERENCES messaging.sidebar_sections (org_id, account_id, id));
            """);
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "sidebar_sections");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "conversation_prefs");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.conversation_prefs;
            DROP TABLE messaging.sidebar_sections;
            """);
    }
}
