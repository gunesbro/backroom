using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A file a message carries, in <c>MessagePosted.v2</c>, <c>MessageEdited</c> and the forward shape of a copy (docs/contracts/phase-2.md, "Live events").
/// <paramref name="Name"/> is for display only; <paramref name="Kind"/> is <c>document</c>, <c>image</c>, <c>spreadsheet</c>, <c>archive</c> or <c>other</c>.
/// The file itself is downloaded over HTTP, where access is checked again.
/// </summary>
[MessagePackObject]
public sealed record LiveAttachment(
    [property: Key("fileId")] Guid FileId,
    [property: Key("name")] string Name,
    [property: Key("size")] long Size,
    [property: Key("kind")] string Kind,
    [property: Key("hasThumbnail")] bool HasThumbnail);
