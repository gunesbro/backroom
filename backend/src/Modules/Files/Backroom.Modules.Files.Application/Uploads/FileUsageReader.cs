using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary><see cref="IOrganizationFileUsage"/>: the counted bytes of the entered organization (one primary-key read).</summary>
internal sealed class FileUsageReader(IFileQuotaStore quotas, IOrganizationContext context) : IOrganizationFileUsage
{
    public async Task<long?> GetCountedBytesAsync(CancellationToken cancellationToken) =>
        await quotas.CountedBytesAsync(context.OrganizationId ?? throw new InvalidOperationException("The request has not entered an organization."), cancellationToken);
}
