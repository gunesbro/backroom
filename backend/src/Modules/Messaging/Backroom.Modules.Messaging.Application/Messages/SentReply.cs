namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>The answer to a reply (Phase 2 step 12): the reply as a send answers it, and the thread it is in.</summary>
internal sealed record SentReply(SentMessage Sent, Guid ThreadId);
