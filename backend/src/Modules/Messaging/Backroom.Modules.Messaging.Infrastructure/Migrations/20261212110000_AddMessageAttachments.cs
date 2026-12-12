using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 22 (docs/contracts/phase-2.md, flow 6 and "Data"): the files a message carries.
/// <list type="bullet">
/// <item><c>message_attachments (org_id, message_id, file_id, position)</c>: at most 10 per message (positions 1 to 10); the primary key serves a page's
/// read (<c>message_id = ANY</c>) and a delete's erasure, <c>(org_id, file_id)</c> is unique (a file is attached once) and serves the download check and the
/// file-deleted consumer. The file's data (name, size, kind) lives in Files; this table holds ids only. <c>ON DELETE CASCADE</c> stays inside this schema.</item>
/// <item>A message may carry files and no text: the length check of <c>messages.text</c> now allows an empty text (the blocks are then an empty array). The
/// upper bound of 4,000 characters stays.</item>
/// </list>
/// The new table is empty; the check is replaced in one statement under a bounded lock wait (the table is validated once, which a Phase 2 table of this size
/// allows in the migration's transaction).
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261212110000_AddMessageAttachments")]
internal sealed class AddMessageAttachments : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            CREATE TABLE messaging.message_attachments (
                org_id uuid NOT NULL,
                message_id uuid NOT NULL,
                file_id uuid NOT NULL,
                position smallint NOT NULL CHECK (position BETWEEN 1 AND 10),
                PRIMARY KEY (message_id, position),
                CONSTRAINT message_attachments_file_key UNIQUE (org_id, file_id),
                FOREIGN KEY (message_id) REFERENCES messaging.messages (id) ON DELETE CASCADE);

            ALTER TABLE messaging.messages DROP CONSTRAINT messages_text_check;
            ALTER TABLE messaging.messages ADD CONSTRAINT messages_text_check CHECK (char_length(text) <= 4000) NOT VALID;
            """);
        // Validated on its own: a weaker lock than the check's first add, and new rows are checked from the start.
        migrationBuilder.Sql("ALTER TABLE messaging.messages VALIDATE CONSTRAINT messages_text_check;");
        migrationBuilder.EnableOrganizationRowLevelSecurity(MessagingDbContext.Schema, "message_attachments");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        // Messages without text get a placeholder so the earlier check holds again; the attachment rows go with the table.
        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP TABLE messaging.message_attachments;
            ALTER TABLE messaging.messages DROP CONSTRAINT messages_text_check;
            """);
        migrationBuilder.OrganizationDataSql(MessagingDbContext.Schema, ["messages"], "UPDATE messaging.messages SET text = '(attachment)' WHERE text = '';");
        migrationBuilder.Sql("""
            ALTER TABLE messaging.messages ADD CONSTRAINT messages_text_check CHECK (char_length(text) BETWEEN 1 AND 4000);
            """);
    }
}
