using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The <c>FileReady</c> payload (docs/contracts/phase-2.md, flow 6 and "Live events"), sent only to the uploader's account group in one organization
/// after the scan found the upload clean. Ids, the status and the kind only: never the file name, type or content.
/// </summary>
[MessagePackObject]
public sealed record FileReadyPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("fileId")] Guid FileId,
    [property: Key("status")] string Status,
    [property: Key("kind")] string Kind)
{
    /// <summary>The only status the event announces: the file can be attached to a message.</summary>
    public const string Ready = "ready";
}
