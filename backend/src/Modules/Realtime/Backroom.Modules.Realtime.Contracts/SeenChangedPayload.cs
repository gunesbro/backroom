using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// A reader has seen messages of the recipient in a DM or group DM (docs/contracts/phase-2.md, flow 2 "Seen" and "Live events"). Sent only
/// to the account group of an author whose own messages the reader newly covered, never to the conversation's group: nobody learns how far
/// someone read other people's messages. <paramref name="SeenUpToSeq"/> is the recipient's own newest message in the newly seen range.
/// Messaging decides who receives it (<see cref="ILiveEventPublisher.PublishAsync(Guid, SeenChangedPayload, CancellationToken)"/>).
/// </summary>
/// <param name="AccountId">The reader.</param>
/// <param name="Epoch">The cell epoch <paramref name="SeenUpToSeq"/> belongs to.</param>
[MessagePackObject]
public sealed record SeenChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("seenUpToSeq")] long SeenUpToSeq,
    [property: Key("epoch")] string Epoch);
