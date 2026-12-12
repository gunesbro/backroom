using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>The file quota of the entered organization: the plan limit when <c>Features:PlanLimits</c> is on, else none (unlimited).</summary>
internal sealed class FileQuotaPolicy(IOrganizationLimits limits, FilesPlanLimitsFeature feature)
{
    public async Task<long?> QuotaBytesAsync(CancellationToken cancellationToken) =>
        feature.Enabled ? (await limits.GetAsync(cancellationToken)).FileQuotaBytes : null;
}
