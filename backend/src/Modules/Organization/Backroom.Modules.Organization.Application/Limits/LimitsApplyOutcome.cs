namespace Backroom.Modules.Organization.Application.Limits;

internal enum LimitsApplyOutcome
{
    Applied,
    Stale,
    UnknownOrganization,
}

/// <summary>What storing limits did; <see cref="HistoryChanged"/> is only meaningful for <see cref="LimitsApplyOutcome.Applied"/>.</summary>
internal readonly record struct LimitsApplyResult(LimitsApplyOutcome Outcome, bool HistoryChanged);
