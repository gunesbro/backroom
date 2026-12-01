using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A root message's thread summary changed (docs/contracts/phase-2.md, "Live events"; docs/adr/0011, "A thread reply on an old root"), sent
/// to the group of the conversation the root is in: its reply count and the time of its latest reply. <paramref name="VersionSeq"/> is the
/// root's new change number and <paramref name="ChangeSeq"/> the conversation's (the same number), so a client that synced the conversation
/// sees the root change even when the root is far back.
/// </summary>
/// <param name="LastReplyAt">The time of the latest reply, ISO 8601 UTC (round-trip format).</param>
/// <param name="Epoch">The cell epoch the numbers belong to.</param>
[MessagePackObject]
public sealed record ThreadSummaryChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("rootMessageId")] Guid RootMessageId,
    [property: Key("threadId")] Guid ThreadId,
    [property: Key("replyCount")] int ReplyCount,
    [property: Key("lastReplyAt")] string LastReplyAt,
    [property: Key("versionSeq")] long VersionSeq,
    [property: Key("changeSeq")] long ChangeSeq,
    [property: Key("epoch")] string Epoch);
