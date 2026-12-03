using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 14: a feed row names the conversation its readers share, except <c>invitation_accepted</c>. Sync filters rows by the reader's access
/// to that conversation and drops a row without one, so the table refuses such rows (the writer already passes a conversation for every other kind).
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261205110000_AddActivityConversationCheck")]
internal sealed class AddActivityConversationCheck : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE messaging.activity
                ADD CONSTRAINT activity_conversation_check CHECK (conversation_id IS NOT NULL OR kind = 'invitation_accepted');
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("ALTER TABLE messaging.activity DROP CONSTRAINT activity_conversation_check;");
    }
}
