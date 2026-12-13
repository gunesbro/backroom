namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>The <c>files.org_usage</c> row of the entered organization (the quota's lock row), in the request's unit of work.</summary>
internal interface IFileQuotaStore
{
    /// <summary>
    /// Makes sure the organization's row exists, then adds <paramref name="size"/> to <c>reserved_bytes</c> in one conditional statement whose row lock
    /// serializes concurrent starts (flow 12, "File quota"). With <paramref name="quotaBytes"/> <see langword="null"/> it always succeeds (reservations
    /// are tracked without a quota). Returns the counted bytes after the reservation, or <see langword="null"/> when the quota would be exceeded
    /// (nothing changed).
    /// </summary>
    Task<long?> TryReserveAsync(Guid organizationId, long size, long? quotaBytes, CancellationToken cancellationToken);

    /// <summary>Used plus reserved bytes; 0 when the organization has no row yet.</summary>
    Task<long> CountedBytesAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>Creates the row when it is missing (provisioning); changes nothing otherwise.</summary>
    Task EnsureRowAsync(Guid organizationId, CancellationToken cancellationToken);
}
