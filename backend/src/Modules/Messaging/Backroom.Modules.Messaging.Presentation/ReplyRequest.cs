using System.Text.Json;

namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// A reply in a thread (docs/contracts/phase-2.md, "HTTP APIs": <c>POST /conversations/{id}/messages/{rootId}/replies</c>): the body of a send
/// (blocks, or plain text) and <c>AlsoSendToChannel</c> ("Kanala da gönder").
/// </summary>
public sealed record ReplyRequest(Guid? ClientMessageId, string? Text, JsonElement? Blocks, bool? AlsoSendToChannel = null, IReadOnlyList<Guid>? Attachments = null);
