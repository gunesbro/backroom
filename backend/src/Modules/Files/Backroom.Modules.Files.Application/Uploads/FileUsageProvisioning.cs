using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>Creates the quota row of a newly provisioned organization (flow 12, "File quota"); idempotent.</summary>
internal sealed class FileUsageProvisioning(IFileQuotaStore quotas) : IOrganizationProvisionedHook
{
    public Task OnProvisionedAsync(Guid organizationId, CancellationToken cancellationToken) => quotas.EnsureRowAsync(organizationId, cancellationToken);
}
