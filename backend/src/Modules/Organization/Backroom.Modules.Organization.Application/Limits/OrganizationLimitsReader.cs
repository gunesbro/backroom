using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Application.Limits;

/// <summary><see cref="IOrganizationLimits"/>: the entered organization's limits from the node's cache, else one primary-key read.</summary>
internal sealed class OrganizationLimitsReader(IOrganizationLimitsStore store, OrganizationLimitsCache cache, IOrganizationContext context) : IOrganizationLimits
{
    public async Task<PlanLimits> GetAsync(CancellationToken cancellationToken)
    {
        var organizationId = context.OrganizationId
            ?? throw new InvalidOperationException("The unit of work has not entered an organization.");
        if (cache.TryGet(organizationId, out var cached))
        {
            return cached;
        }

        // An organization this cell does not know is not cached (it may arrive any moment) and has no limits.
        if (await store.GetAsync(organizationId, cancellationToken) is not { } limits)
        {
            return PlanLimits.Unlimited;
        }

        cache.Set(organizationId, limits);
        return limits;
    }
}
