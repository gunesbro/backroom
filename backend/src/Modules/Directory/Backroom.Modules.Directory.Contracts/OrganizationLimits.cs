namespace Backroom.Modules.Directory.Contracts;

/// <summary>
/// The plan limits of an organization (docs/contracts/phase-2.md, flow 12). <see langword="null"/> means unlimited. Both are
/// unlimited by default; <paramref name="Version"/> is 0 until operations set them for the first time and grows by one on every change.
/// </summary>
public sealed record OrganizationLimits(int? VisibleHistoryDays, long? FileQuotaBytes, long Version)
{
    /// <summary>The most days of visible history that can be set.</summary>
    public const int MaxVisibleHistoryDays = 3650;
}
