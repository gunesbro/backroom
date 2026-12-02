using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// One conversation. <paramref name="ParticipantAccountIds"/> (the other open members of a DM or group DM, at most 8) is present only for those
/// kinds and with <c>Features:DirectMessages</c>.
/// </summary>
public sealed record ConversationDetailResponse(
    Guid Id,
    string Kind,
    string? Name,
    string? Description,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ArchivedAt,
    int MemberCount,
    Guid? OwnerAccountId,
    string? Role,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? ParticipantAccountIds = null);
