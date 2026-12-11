using Backroom.BuildingBlocks.Domain.Errors;

namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// Applies the plan limits the control plane sent (docs/contracts/phase-2.md, flow 12). Called by ControlPlaneConnector for
/// <c>OrganizationLimitsChanged</c> (and for the limits in a <c>FullSync</c> answer), in the unit of work that records the message,
/// which is already in the organization.
/// </summary>
public interface IOrganizationLimitsApplication
{
    /// <summary>
    /// Stores the limits and writes <see cref="OrganizationLimitsChangedEvent"/> to the outbox in the same unit of work, but only when
    /// <paramref name="version"/> is newer than the stored one: an older or equal version changes nothing and succeeds (the message is
    /// settled). Failures: <c>organization.limits_invalid</c> (<see cref="ErrorKind.Validation"/>, final) and
    /// <c>organization.not_found</c> (<see cref="ErrorKind.NotFound"/>: this cell does not know the organization yet, so the caller retries).
    /// </summary>
    Task<Result> ApplyAsync(PlanLimits limits, long version, CancellationToken cancellationToken);
}
