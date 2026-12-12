using Backroom.BuildingBlocks.Domain.Errors;

namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>An upload start: the started upload, or an error; a quota refusal also says how much is counted (<c>409 files.quota_exceeded { usedBytes, quotaBytes }</c>).</summary>
internal sealed record StartOutcome(StartedUpload? Upload, Error? Error, QuotaUsage? Refused)
{
    public bool IsSuccess => Upload is not null;

    public static StartOutcome Started(StartedUpload upload) => new(upload, null, null);

    public static StartOutcome Failed(Error error) => new(null, error, null);

    public static StartOutcome QuotaRefused(Error error, QuotaUsage usage) => new(null, error, usage);
}
