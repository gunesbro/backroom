namespace Backroom.Modules.CellManagement.Presentation;

/// <summary>Both plan limits of an organization; <see langword="null"/> (or absent) is unlimited.</summary>
public sealed record OrganizationLimitsRequest(int? VisibleHistoryDays, long? FileQuotaBytes);
