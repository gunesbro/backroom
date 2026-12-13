namespace Backroom.Modules.Files.Application.Uploads;

/// <summary><paramref name="Usage"/> is set when the organization has a file quota (flow 12): the counted bytes including this upload, and the quota.</summary>
internal sealed record StartedUpload(Guid FileId, Uri UploadUrl, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt, QuotaUsage? Usage = null);
