namespace Backroom.Modules.Organization.Presentation;

/// <summary>The organization's plan limits as a member sees them (<see langword="null"/> is unlimited).</summary>
public sealed record OrganizationLimitsResponse(int? VisibleHistoryDays, long? FileQuotaBytes);
