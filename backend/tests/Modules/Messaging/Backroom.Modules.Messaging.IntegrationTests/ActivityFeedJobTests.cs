using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Messaging.Application.Feed;
using Backroom.Modules.Messaging.Infrastructure;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;

namespace Backroom.Modules.Messaging.IntegrationTests;

/// <summary>
/// The feed retention job (docs/adr/0011, "Content and retention"; docs/adr/0010): rows older than 30 days go in bounded batches, as the
/// maintenance role, which can read no content column of the table. The cursor rows stay; pending marks older than the retention go with the rows.
/// </summary>
[Collection(CellCollection.Name)]
public sealed class ActivityFeedJobTests(PostgresDatabase database, KeycloakRealm keycloak) : ActivityFeedTestBase(database, keycloak)
{
    private static readonly DateTimeOffset s_now = new(2002, 3, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _time = new(s_now);


    [Fact]
    public async Task Retention_DeletesRowsOlderThanThirtyDaysInBatchesAcrossOrganizationsAndKeepsTheRestAsync()
    {
        await ClearOldRowsAsync();
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        for (var n = 1; n <= 7; n++)
        {
            await AddRowAsync(n % 2 == 0 ? first : second, account, n, s_now - ActivityFeed.Retention - TimeSpan.FromSeconds(n));
        }

        await AddRowAsync(first, account, 100, s_now - ActivityFeed.Retention + TimeSpan.FromSeconds(1));
        await AddRowAsync(second, account, 101, s_now.AddDays(-1));
        await ExecuteAsync("INSERT INTO messaging.activity_cursors (org_id, account_id, last_seq) VALUES ($1, $2, 101)", second, account);
        for (var n = 0; n < 4; n++)
        {
            await ExecuteAsync("INSERT INTO messaging.feed_pending (org_id, event_id, created_at) VALUES ($1, $2, $3)", second, Guid.CreateVersion7(), s_now.AddDays(-90 - n));
        }

        await ExecuteAsync("INSERT INTO messaging.feed_pending (org_id, event_id, created_at) VALUES ($1, $2, $3)", second, Guid.CreateVersion7(), s_now.AddDays(-1));

        var batches = new List<int>();
        var job = new ActivityRetentionJob(_time, NullLogger<ActivityRetentionJob>.Instance, batchSize: 3);
        await using var connection = await OpenMaintenanceAsync();
        int handled;
        do
        {
            await using var transaction = await connection.BeginTransactionAsync(CancellationToken);
            handled = await job.RunBatchAsync(connection, transaction, CancellationToken);
            await transaction.CommitAsync(CancellationToken);
            batches.Add(handled);
        }
        while (handled == job.BatchSize);

        batches.Should().Equal(3, 3, 1); // the four old pending marks go in the same batches (3, then 1)
        (await CountAsync("SELECT count(*) FROM messaging.activity WHERE account_id = $1", account)).Should().Be(2);
        (await CountAsync("SELECT count(*) FROM messaging.activity_cursors WHERE account_id = $1", account)).Should().Be(1, "numbers never go back");
        (await CountAsync("SELECT count(*) FROM messaging.feed_pending WHERE org_id = $1", second)).Should().Be(1, "old marks go, a recent one stays");
        var backlog = await job.MeasureBacklogAsync(connection, CancellationToken);
        backlog.Count.Should().Be(0);
    }

    [Fact]
    public async Task MaintenanceRole_CanReadNoContentColumnOfTheFeedAsync()
    {
        await using var connection = await OpenMaintenanceAsync();
        string[] forbidden =
        [
            "SELECT kind FROM messaging.activity LIMIT 1",
            "SELECT conversation_id FROM messaging.activity LIMIT 1",
            "SELECT message_id FROM messaging.activity LIMIT 1",
            "SELECT actor_account_id FROM messaging.activity LIMIT 1",
            "SELECT 1 FROM messaging.activity_cursors LIMIT 1",
            "SELECT 1 FROM messaging.mention_settings LIMIT 1",
        ];
        foreach (var sql in forbidden)
        {
            var read = async () =>
            {
#pragma warning disable CA2100 // Constant statements of this test.
                await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
                await command.ExecuteScalarAsync(CancellationToken);
            };
            (await read.Should().ThrowAsync<PostgresException>(sql)).Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, sql);
        }
    }

    [Fact]
    public async Task MeasureBacklog_CountsDueRowsAndReportsWhenTheOldestBecameDueAsync()
    {
        await ClearOldRowsAsync();
        var org = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        await AddRowAsync(org, account, 1, s_now.AddDays(-45));
        await AddRowAsync(org, account, 2, s_now.AddDays(-31));
        await AddRowAsync(org, account, 3, s_now.AddDays(-2));
        var job = new ActivityRetentionJob(_time, NullLogger<ActivityRetentionJob>.Instance);
        await using var connection = await OpenMaintenanceAsync();

        var backlog = await job.MeasureBacklogAsync(connection, CancellationToken);

        backlog.Count.Should().BeGreaterThanOrEqualTo(2);
        backlog.OldestDue.Should().BeOnOrBefore(s_now.AddDays(-45) + ActivityFeed.Retention);
    }

    // Rows of the other tests of this class have the fake clock's old dates; the cell's own tests write real dates.
    private Task ClearOldRowsAsync() => ExecuteAsync("DELETE FROM messaging.activity WHERE created_at < '2010-01-01'");

    private async Task<NpgsqlConnection> OpenMaintenanceAsync()
    {
        var connection = new NpgsqlConnection(Database.MaintenanceConnectionString);
        await connection.OpenAsync(CancellationToken);
        return connection;
    }

    private Task AddRowAsync(Guid organizationId, Guid accountId, long seq, DateTimeOffset createdAt) => ExecuteAsync(
        "INSERT INTO messaging.activity (org_id, account_id, seq, kind, actor_account_id, created_at) VALUES ($1, $2, $3, 'invitation_accepted', $4, $5)",
        organizationId, accountId, seq, Guid.CreateVersion7(), createdAt);

    private async Task<long> CountAsync(string sql, Guid parameter) => (long)(await QuerySingleAsync(sql, parameter))[0]!;
}
