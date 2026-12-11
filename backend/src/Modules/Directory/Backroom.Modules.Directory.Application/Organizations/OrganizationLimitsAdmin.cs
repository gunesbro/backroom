using Backroom.BuildingBlocks.Application.Persistence;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.ControlPlane.Contracts.V1;
using Backroom.Modules.CellManagement.Contracts;
using Backroom.Modules.Directory.Contracts;

namespace Backroom.Modules.Directory.Application.Organizations;

/// <summary>
/// Sets an organization's plan limits (docs/contracts/phase-2.md, flow 12): validates them, stores them with a new version and enqueues
/// <c>OrganizationLimitsChanged</c> for the organization's cell, all in one unit of work, so the cell is told if and only if the change
/// commits. The organization row stays locked from the update to the commit, so two changes are enqueued in the order of their versions.
/// </summary>
internal sealed class OrganizationLimitsAdmin(IUnitOfWork unitOfWork, IOrganizationStore organizations, ICellLinkOutbox outbox) : IOrganizationLimitsAdmin
{
    public async Task<Result<OrganizationLimits>> SetAsync(
        Guid organizationId, int? visibleHistoryDays, long? fileQuotaBytes, CancellationToken cancellationToken)
    {
        if (visibleHistoryDays is < 1 or > OrganizationLimits.MaxVisibleHistoryDays || fileQuotaBytes is <= 0)
        {
            return DirectoryErrors.LimitsInvalid;
        }

        await unitOfWork.BeginAsync(cancellationToken);
        if (await organizations.SetLimitsAsync(organizationId, visibleHistoryDays, fileQuotaBytes, cancellationToken) is not var (cellId, limits))
        {
            await unitOfWork.RollbackAsync(cancellationToken);
            return DirectoryErrors.OrganizationNotFound;
        }

        await outbox.EnqueueAsync(
            cellId,
            new ConnectResponse
            {
                OrganizationLimitsChanged = new OrganizationLimitsChanged
                {
                    OrganizationId = organizationId.ToString("D"),
                    VisibleHistoryDays = (uint)(limits.VisibleHistoryDays ?? 0),
                    FileQuotaBytes = (ulong)(limits.FileQuotaBytes ?? 0),
                    Version = (ulong)limits.Version,
                },
            },
            cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);
        return limits;
    }
}
