namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>The kinds of message (docs/contracts/phase-2.md, "Data": <c>text|poll|thread_broadcast</c>), as stored and as carried in live events.</summary>
internal static class MessageKinds
{
    public const string Text = "text";

    public const string Poll = "poll";

    /// <summary>A reference row in a channel that shows a thread reply ("Kanala da gönder", Phase 2 step 12).</summary>
    public const string ThreadBroadcast = "thread_broadcast";
}
