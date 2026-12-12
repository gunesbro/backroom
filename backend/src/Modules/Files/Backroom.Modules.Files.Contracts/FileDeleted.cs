using Backroom.BuildingBlocks.Domain.Events;

namespace Backroom.Modules.Files.Contracts;

/// <summary>
/// A file was deleted by its uploader or a moderator (docs/contracts/phase-2.md, "Integration events"). Ids only. <paramref name="MessageId"/> is the
/// message that carried it, <see langword="null"/> for a file no message carried.
/// </summary>
public sealed record FileDeleted(
    Guid EventId,
    Guid OrgId,
    DateTimeOffset OccurredAt,
    Guid FileId,
    Guid? MessageId) : IIntegrationEvent
{
    public static string EventType => "files.file-deleted.v1";
}
