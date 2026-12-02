using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// What a <c>thread_broadcast</c> row in a channel refers to (docs/contracts/phase-2.md, flow 1 "Threads", "also send to channel"): the reply
/// whose content the row shows and the reply's thread.
/// </summary>
[MessagePackObject]
public sealed record LiveBroadcast(
    [property: Key("messageId")] Guid MessageId,
    [property: Key("threadId")] Guid ThreadId,
    [property: Key("rootMessageId")] Guid RootMessageId);
