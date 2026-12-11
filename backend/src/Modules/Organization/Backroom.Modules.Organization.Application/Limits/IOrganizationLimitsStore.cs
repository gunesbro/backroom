using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Application.Limits;

/// <summary>The plan limits columns of <c>organization.organizations</c>, in the scope's unit of work (row-level security applies).</summary>
internal interface IOrganizationLimitsStore
{
    /// <summary>The entered organization's limits, or <see langword="null"/> if this cell has no such organization.</summary>
    Task<PlanLimits?> GetAsync(Guid organizationId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the limits when <paramref name="version"/> is greater than the stored one (one conditional update, so racing messages can only
    /// move the version forward). <see cref="LimitsApplyOutcome.Stale"/> when it is not, <see cref="LimitsApplyOutcome.UnknownOrganization"/>
    /// when there is no such organization. The result also says whether the visible history days differ from the stored ones (read under the same row lock).
    /// </summary>
    Task<LimitsApplyResult> ApplyAsync(Guid organizationId, PlanLimits limits, long version, CancellationToken cancellationToken);
}
