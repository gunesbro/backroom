using System.Text.Json.Serialization;

namespace Backroom.Modules.Files.Presentation;

/// <summary>
/// A <c>PUT</c> of the file to <paramref name="UploadUrl"/> with exactly <paramref name="Headers"/>, before <paramref name="ExpiresAt"/>.
/// <paramref name="Usage"/> is there only when the organization has a file quota (flow 12): the bytes counted toward it, this upload included.
/// </summary>
public sealed record StartUploadResponse(
    Guid FileId,
    Uri UploadUrl,
    string Method,
    IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset ExpiresAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QuotaUsageResponse? Usage = null);

/// <summary>The bytes that count toward the organization's file quota (completed files plus uploads under way) and the quota.</summary>
public sealed record QuotaUsageResponse(long UsedBytes, long QuotaBytes);
