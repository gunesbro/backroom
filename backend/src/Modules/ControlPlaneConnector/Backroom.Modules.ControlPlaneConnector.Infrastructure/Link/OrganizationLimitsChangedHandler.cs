using System.Diagnostics.CodeAnalysis;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.ControlPlane.Contracts.V1;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.ControlPlaneConnector.Infrastructure.Link;

/// <summary>
/// <c>OrganizationLimitsChanged</c> → <see cref="IOrganizationLimitsApplication"/> (docs/contracts/phase-2.md, flow 12), in the receiver's
/// unit of work, which is already in the organization. Only a newer version changes anything (an older or equal one is acknowledged and
/// ignored). A message that is not valid is refused for good (non-retryable <c>Nack</c>); an organization this cell does not know yet is a
/// retryable one, never an <c>Ack</c>, so the limits are not lost. Registered only behind <c>Features:PlanLimits</c>: with the flag off the
/// type has no handler and the control plane keeps the message.
/// </summary>
internal sealed class OrganizationLimitsChangedHandler(IOrganizationLimitsApplication limits) : IDownstreamHandler<OrganizationLimitsChanged>
{
    public const string InvalidCode = "organization.limits_invalid";

    public async Task HandleAsync(Guid messageId, OrganizationLimitsChanged message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!TryRead(message, out _, out var planLimits, out var version))
        {
            throw new LinkMessageRejectedException(InvalidCode);
        }

        var result = await limits.ApplyAsync(planLimits, version, cancellationToken);
        if (result.Error is not { } error)
        {
            return;
        }

        if (error.Kind == ErrorKind.NotFound)
        {
            throw new LinkPrerequisiteMissingException(error.Code);
        }

        throw new LinkMessageRejectedException(error.Code);
    }

    /// <summary>Reads a message from the control plane (or a <c>FullSync</c> answer); <see langword="false"/> when it is not valid. 0 is unlimited.</summary>
    internal static bool TryRead(
        OrganizationLimitsChanged message, out Guid organizationId, [NotNullWhen(true)] out PlanLimits? limits, out long version)
    {
        limits = null;
        version = 0;
        if (!Guid.TryParse(message.OrganizationId, out organizationId) || organizationId == Guid.Empty
            || message.Version is 0 or > long.MaxValue
            || message.VisibleHistoryDays > PlanLimits.MaxVisibleHistoryDays
            || message.FileQuotaBytes > long.MaxValue)
        {
            return false;
        }

        version = (long)message.Version;
        limits = new PlanLimits(
            message.VisibleHistoryDays == 0 ? null : (int)message.VisibleHistoryDays,
            message.FileQuotaBytes == 0 ? null : (long)message.FileQuotaBytes);
        return true;
    }
}
