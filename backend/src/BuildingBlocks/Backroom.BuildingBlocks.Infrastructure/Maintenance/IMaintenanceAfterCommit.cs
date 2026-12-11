using Npgsql;

namespace Backroom.BuildingBlocks.Infrastructure.Maintenance;

/// <summary>
/// Optional addition to <see cref="IMaintenanceJob"/>: the runner calls it right after a batch's transaction committed, with the run's connection
/// (outside any transaction), so a job can announce or clean up what only a committed batch may announce (a live notice, an object delete) without
/// waiting for its next run. It is not called when the batch failed or rolled back. Best effort: an exception is logged and does not fail the run.
/// </summary>
public interface IMaintenanceAfterCommit
{
    Task AfterCommitAsync(NpgsqlConnection connection, CancellationToken cancellationToken);
}
