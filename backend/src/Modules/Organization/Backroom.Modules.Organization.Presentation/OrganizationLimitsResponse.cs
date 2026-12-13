using System.Text.Json.Serialization;

namespace Backroom.Modules.Organization.Presentation;

/// <summary>
/// The organization's plan limits as a member sees them (<see langword="null"/> is unlimited). <paramref name="Usage"/> is there only for a
/// member with <c>organization.manage-settings</c>.
/// </summary>
public sealed record OrganizationLimitsResponse(
    int? VisibleHistoryDays,
    long? FileQuotaBytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LimitsUsageResponse? Usage = null);

/// <summary>
/// The file bytes that count toward the quota (completed files plus the declared size of uploads under way) and the quota
/// (<see langword="null"/> is unlimited).
/// </summary>
public sealed record LimitsUsageResponse(long UsedBytes, long? QuotaBytes);
