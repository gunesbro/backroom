namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A file a message carries (docs/contracts/phase-2.md, flow 6 and "Server details (step 22)"). <c>Name</c> is for display only; <c>Kind</c> is <c>document</c>,
/// <c>image</c>, <c>spreadsheet</c>, <c>archive</c> or <c>other</c>. The bytes come from <c>GET /files/{FileId}/download</c>, which checks access again.
/// </summary>
public sealed record AttachmentResponse(Guid FileId, string Name, long Size, string Kind, bool HasThumbnail);
