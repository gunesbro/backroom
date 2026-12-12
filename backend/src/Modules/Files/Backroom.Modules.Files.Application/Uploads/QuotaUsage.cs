namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>The bytes that count toward an organization's file quota: completed files plus the declared size of uploads under way. <see cref="QuotaBytes"/> is <see langword="null"/> when unlimited.</summary>
internal readonly record struct QuotaUsage(long UsedBytes, long? QuotaBytes);
