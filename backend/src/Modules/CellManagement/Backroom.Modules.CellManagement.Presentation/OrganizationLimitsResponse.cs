namespace Backroom.Modules.CellManagement.Presentation;

/// <summary>The stored limits; <paramref name="Version"/> is a string like the cell epoch.</summary>
public sealed record OrganizationLimitsResponse(Guid OrganizationId, int? VisibleHistoryDays, long? FileQuotaBytes, string Version);
