using System.Text.Json.Serialization;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The messages around one message, newest first (docs/contracts/phase-2.md, "Jump to a message"); <c>Before</c> and <c>After</c> are the cursors of the following
/// reads. <c>HistoryBoundary</c> is present when the organization's plan hides older messages (the older side stops at it).
/// </summary>
public sealed record MessagesAroundResponse(
    IReadOnlyList<MessageResponse> Items,
    long? Before,
    long? After,
    MessageAnchorResponse Anchor,
    string Epoch,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HistoryBoundaryResponse? HistoryBoundary = null);

/// <summary>The message the read was about.</summary>
public sealed record MessageAnchorResponse(Guid Id, long Seq);
