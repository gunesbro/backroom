using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Backroom.Modules.Files.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 25 (docs/contracts/phase-2.md, "Server details (step 25, tabs)"): the indexes of a conversation's Files tab, newest first by <c>(created_at, id)</c>.
/// Only attached files are ever listed, so each index is partial on <c>status = 'attached'</c> (a file that is not attached, deleted or expired is in none of them and
/// costs them nothing). <c>files_conversation_idx</c> serves the unfiltered tab, <c>files_conversation_kind_idx</c> the kind filter (Belgeler, Görseller, Tablolar) and
/// <c>files_conversation_uploader_idx</c> the "Paylaşan" filter; a request with both filters uses whichever of the two the planner finds more selective and checks the other column on the rows it walks. The
/// statements take the lock of <c>CREATE INDEX</c> (it blocks writes to <c>files</c> while it builds), bounded by the lock timeout; that is fine only before the first
/// release (afterwards the indexes are built <c>CONCURRENTLY</c> in a migration that suppresses its transaction). No table and no data step.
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

            CREATE INDEX files_conversation_idx ON files.files (conversation_id, created_at DESC, id DESC) WHERE status = 'attached';
            CREATE INDEX files_conversation_kind_idx ON files.files (conversation_id, kind, created_at DESC, id DESC) WHERE status = 'attached';
            CREATE INDEX files_conversation_uploader_idx ON files.files (conversation_id, uploader_account_id, created_at DESC, id DESC) WHERE status = 'attached';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.Sql("""
            SET LOCAL lock_timeout = '5s';

            DROP INDEX files.files_conversation_uploader_idx;
            DROP INDEX files.files_conversation_kind_idx;
            DROP INDEX files.files_conversation_idx;
            """);
    }
}
