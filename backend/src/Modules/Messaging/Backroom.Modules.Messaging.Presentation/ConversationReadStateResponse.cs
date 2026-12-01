namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The caller's read state of a conversation in their list (docs/contracts/phase-2.md, flow 3): <c>unreadCount</c> is capped at 100
/// (clients show "99+" from 100). The numbers belong to the list's <c>epoch</c>.
/// </summary>
public sealed record ConversationReadStateResponse(long LastReadSeq, long Version, int UnreadCount);
