namespace Backroom.Modules.Messaging.Presentation;

/// <summary>The answer to a reply: <c>{ message, threadId }</c> (docs/contracts/phase-2.md, "HTTP APIs").</summary>
public sealed record SentReplyResponse(SentMessageResponse Message, Guid ThreadId);
