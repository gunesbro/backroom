using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.ControlPlane.Contracts.V1;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.ControlPlaneConnector.Infrastructure.Link;

/// <summary>
/// Applies the plan limits a <c>FullSync</c> answer carries (docs/contracts/phase-2.md, flow 12), so a lost <c>OrganizationLimitsChanged</c>
/// is repaired. Each organization is its own unit of work in that organization, with the same rule as the message: only a newer version
/// changes anything. An organization this cell does not know yet is skipped (the next run tries again). Registered only behind
/// <c>Features:PlanLimits</c>.
/// </summary>
internal sealed partial class FullSyncLimits(IServiceScopeFactory scopes, ILogger<FullSyncLimits> logger)
{
    /// <summary>More organizations than this in one answer are ignored (the control plane sends at most 10,000).</summary>
    internal const int MaxOrganizations = 10_000;

    [SuppressMessage("Design", "CA1031", Justification = "One organization's failure must not keep the others from being repaired.")]
    public async Task<int> ApplyAsync(IEnumerable<OrganizationAssignment> organizations, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(organizations);
        var applied = 0;
        var failed = 0;
        foreach (var assignment in organizations.Take(MaxOrganizations))
        {
            if (assignment.Limits is not { } message)
            {
                continue;
            }

            try
            {
                if (!OrganizationLimitsChangedHandler.TryRead(message, out var organizationId, out var limits, out var version)
                    || !Guid.TryParse(assignment.OrganizationId, out var assigned) || assigned != organizationId)
                {
                    failed++;
                    continue;
                }

                await using var scope = scopes.CreateAsyncScope();
                scope.ServiceProvider.GetRequiredService<OrganizationContext>().Enter(organizationId);
                var session = scope.ServiceProvider.GetRequiredService<DatabaseSession>();
                await session.BeginAsync(cancellationToken);
                var result = await scope.ServiceProvider.GetRequiredService<IOrganizationLimitsApplication>().ApplyAsync(limits, version, cancellationToken);
                if (result.IsSuccess)
                {
                    await session.CommitAsync(cancellationToken);
                    await (scope.ServiceProvider.GetService<AfterCommitActions>()?.RunAsync(cancellationToken) ?? Task.CompletedTask);
                    applied++;
                }
                else if (result.Error.Kind != ErrorKind.NotFound)
                {
                    failed++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                failed++;
                LogFailed(logger, exception.GetType().Name);
            }
        }

        LogDone(logger, applied, failed);
        return applied;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Applying plan limits from FullSync failed with {ExceptionType}.")]
    private static partial void LogFailed(ILogger logger, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "FullSync checked the plan limits of {Applied} organizations ({Failed} failed).")]
    private static partial void LogDone(ILogger logger, int applied, int failed);
}
