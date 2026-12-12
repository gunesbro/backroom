using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Files.Contracts;

/// <summary>
/// The thumbnails of an attached image were made (docs/contracts/phase-2.md, "Server details (step 25, thumbnails)"): the thumbnail job, which runs as the maintenance role and reads no
/// name or content, writes it with the thumbnail rows in one transaction, only when the file is <c>attached</c> at that moment. Messaging's consumer tells the clients of the message that
/// carries the file. Ids only. Delivery is at least once; the consumer announces nothing twice for the same change.
/// </summary>
public sealed record FileThumbnailsReady(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid FileId) : IIntegrationEvent
{
    public static string EventType => "files.thumbnails-ready.v1";
}
