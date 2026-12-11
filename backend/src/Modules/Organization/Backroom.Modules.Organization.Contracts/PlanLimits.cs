namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// The plan limits of an organization (docs/contracts/phase-2.md, flow 12); <see langword="null"/> is unlimited, the default. The
/// visible-from moment is not stored: readers compute it from <see cref="VisibleHistoryDays"/> and their <see cref="TimeProvider"/>.
/// </summary>
public sealed record PlanLimits(int? VisibleHistoryDays, long? FileQuotaBytes)
{
    /// <summary>The most days of visible history (the control plane refuses more).</summary>
    public const int MaxVisibleHistoryDays = 3650;

    public static PlanLimits Unlimited { get; } = new(null, null);
}
