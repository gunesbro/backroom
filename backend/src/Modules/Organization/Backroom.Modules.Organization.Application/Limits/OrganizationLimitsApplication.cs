using Microsoft.Extensions.Logging;
using Backroom.BuildingBlocks.Application.Messaging;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.BuildingBlocks.Domain.Errors;
using Backroom.Modules.Organization.Contracts;

namespace Backroom.Modules.Organization.Application.Limits;

/// <summary>
/// Applies the plan limits of <c>OrganizationLimitsChanged</c> (docs/contracts/phase-2.md, flow 12): only a newer version is stored, and
/// <see cref="OrganizationLimitsChangedEvent"/> is written to the outbox in the same unit of work. The same version again, or an older
/// one, changes nothing and writes nothing, so a resend or a late message never repeats the announcement or moves the limits back.
/// </summary>
internal sealed partial class OrganizationLimitsApplication(
    IOrganizationLimitsStore store,
    OrganizationLimitsCache cache,
    IOutbox outbox,
    AfterCommitActions afterCommit,
    IOrganizationContext context,
    TimeProvider timeProvider,
    ILogger<OrganizationLimitsApplication> logger) : IOrganizationLimitsApplication
{
    public static readonly Error Invalid =
        Error.Validation("organization.limits_invalid", "The visible history (1 to 3,650 days) or the file quota (above 0 bytes) is not valid.");

    public static readonly Error NotFound =
        Error.NotFound("organization.not_found", "The organization was not found.");

    public async Task<Result> ApplyAsync(PlanLimits limits, long version, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var organizationId = context.OrganizationId
            ?? throw new InvalidOperationException("The unit of work has not entered an organization.");
        if (version < 1
            || limits.VisibleHistoryDays is < 1 or > PlanLimits.MaxVisibleHistoryDays
            || limits.FileQuotaBytes is <= 0)
        {
            return Invalid;
        }

        var applied = await store.ApplyAsync(organizationId, limits, version, cancellationToken);
        switch (applied.Outcome)
        {
            case LimitsApplyOutcome.UnknownOrganization:
                return NotFound;
            case LimitsApplyOutcome.Stale:
                LogStale(logger, organizationId, version);
                return Result.Success;
        }

        var now = timeProvider.GetUtcNow();
        await outbox.AddAsync(
            new OrganizationLimitsChangedEvent(Guid.CreateVersion7(now), organizationId, now, limits.VisibleHistoryDays, limits.FileQuotaBytes, version, applied.HistoryChanged),
            cancellationToken);
        // After the commit (a rolled-back change must not clear a copy that is still right, and a reader between the clear and the commit
        // would cache the old values again). This node drops its copy; other nodes follow when theirs expires.
        afterCommit.Add(_ =>
        {
            cache.Invalidate(organizationId);
            return Task.CompletedTask;
        });
        LogApplied(logger, organizationId, version);
        return Result.Success;
    }

    [LoggerMessage(EventId = 31, Level = LogLevel.Information, Message = "Plan limits of organization {OrganizationId} set to version {Version}.")]
    private static partial void LogApplied(ILogger logger, Guid organizationId, long version);

    [LoggerMessage(EventId = 32, Level = LogLevel.Information, Message = "Plan limits version {Version} of organization {OrganizationId} ignored: not newer than the stored one.")]
    private static partial void LogStale(ILogger logger, Guid organizationId, long version);
}
