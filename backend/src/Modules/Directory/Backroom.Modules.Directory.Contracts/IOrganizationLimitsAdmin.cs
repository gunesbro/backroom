using Backroom.BuildingBlocks.Domain.Errors;

namespace Backroom.Modules.Directory.Contracts;

/// <summary>
/// Operations set an organization's plan limits (docs/contracts/phase-2.md, flow 12), called by the operations endpoint. In one unit
/// of work it stores the limits with a new version and enqueues <c>OrganizationLimitsChanged</c> for the organization's cell.
/// </summary>
public interface IOrganizationLimitsAdmin
{
    /// <summary>
    /// Replaces both limits (<see langword="null"/> = unlimited). Failures: <c>directory.limits_invalid</c> (<see cref="ErrorKind.Validation"/>:
    /// days outside 1 to 3,650, or a quota that is not above 0) and <c>directory.organization_not_found</c> (<see cref="ErrorKind.NotFound"/>:
    /// unknown, still being provisioned or failed). Returns the stored limits with the new version.
    /// </summary>
    Task<Result<OrganizationLimits>> SetAsync(Guid organizationId, int? visibleHistoryDays, long? fileQuotaBytes, CancellationToken cancellationToken);
}
