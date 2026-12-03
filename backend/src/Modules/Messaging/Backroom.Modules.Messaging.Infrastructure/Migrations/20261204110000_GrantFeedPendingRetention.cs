using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;

namespace Backroom.Modules.Messaging.Infrastructure.Migrations;

/// <summary>
/// Phase 2 step 13 (docs/adr/0011): the feed retention job also deletes <c>feed_pending</c> marks older than the feed retention, because a
/// cursor that old needs a full resync anyway. The maintenance role reads the key and <c>created_at</c> and holds <c>DELETE</c>; it can
/// read nothing else (the table holds nothing else).
/// </summary>
[DbContext(typeof(MessagingDbContext))]
[Migration("20261204110000_GrantFeedPendingRetention")]
internal sealed class GrantFeedPendingRetention : Migration
{
    private static readonly string[] s_select = ["org_id", "event_id", "created_at"];

    // FOR UPDATE SKIP LOCKED needs an UPDATE privilege on one column; the job never updates it.
    private static readonly string[] s_update = ["created_at"];

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.GrantMaintenanceColumns(MessagingDbContext.Schema, "feed_pending", s_select, s_update);
        migrationBuilder.GrantMaintenanceDelete(MessagingDbContext.Schema, "feed_pending");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        migrationBuilder.RevokeMaintenanceGrants(MessagingDbContext.Schema, "feed_pending");
    }
}
