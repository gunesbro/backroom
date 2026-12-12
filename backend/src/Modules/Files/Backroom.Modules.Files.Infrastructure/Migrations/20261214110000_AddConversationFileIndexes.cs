using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Persistence;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 25 (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): <c>shared_at</c>, the carrying message's creation time (set when the file is attached;
/// the Files tab lists and pages by it, newest first by <c>(shared_at, id)</c>, so it stops exactly where the plan's history boundary does and a cursor never names a
/// hidden file), and the indexes of a conversation's Files tab.
/// Only attached files are ever listed, so each index is partial on <c>status = 'attached'</c> (a file that is not attached, deleted or expired is in none of them and
/// costs them nothing). <c>files_conversation_idx</c> serves the unfiltered tab, <c>files_conversation_kind_idx</c> the kind filter (Belgeler, Görseller, Tablolar),
/// <c>files_conversation_uploader_idx</c> the "Paylaşan" filter and <c>files_conversation_uploader_kind_idx</c> both. Attached files that exist before this migration (development data
/// only, the feature is not released) get <c>shared_at = created_at</c>. The statements take the lock of <c>ALTER TABLE</c> and <c>CREATE INDEX</c> (they block writes to
/// <c>files</c> while they run), bounded by the lock timeout; that is fine only before the first release (afterwards the indexes are built <c>CONCURRENTLY</c> in a migration
/// that suppresses its transaction).
/// </summary>
[DbContext(typeof(FilesDbContext))]
[Migration("20261214110000_AddConversationFileIndexes")]
internal sealed class AddConversationFileIndexes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            ALTER TABLE files.files ADD COLUMN shared_at timestamptz;
            """);
        migrationBuilder.OrganizationDataSql(FilesDbContext.Schema, ["files"], "UPDATE files.files SET shared_at = created_at WHERE status = 'attached';");
        migrationBuilder.Sql("""
            ALTER TABLE files.files ADD CONSTRAINT files_shared_check CHECK (status <> 'attached' OR shared_at IS NOT NULL);

            CREATE INDEX files_conversation_idx ON files.files (conversation_id, shared_at DESC, id DESC) WHERE status = 'attached';
            CREATE INDEX files_conversation_kind_idx ON files.files (conversation_id, kind, shared_at DESC, id DESC) WHERE status = 'attached';
            CREATE INDEX files_conversation_uploader_idx ON files.files (conversation_id, uploader_account_id, shared_at DESC, id DESC) WHERE status = 'attached';
            CREATE INDEX files_conversation_uploader_kind_idx ON files.files (conversation_id, uploader_account_id, kind, shared_at DESC, id DESC) WHERE status = 'attached';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX files.files_conversation_uploader_kind_idx;
            DROP INDEX files.files_conversation_uploader_idx;
            DROP INDEX files.files_conversation_kind_idx;
            DROP INDEX files.files_conversation_idx;
            ALTER TABLE files.files DROP CONSTRAINT files_shared_check;
            ALTER TABLE files.files DROP COLUMN shared_at;
            """);
    }
}
