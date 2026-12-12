using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Application.Limits;

/// <summary>The file usage of a host without Files: nothing is counted, so the limits view shows no usage.</summary>
internal sealed class NoFileUsage : IOrganizationFileUsage
{
    public Task<long?> GetCountedBytesAsync(CancellationToken cancellationToken) => Task.FromResult<long?>(null);
}
