using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The <c>ActivityAdded</c> payload (docs/contracts/phase-2.md, "Live events"): a row was added to the person's activity feed, sent to
/// that person's own account group only. Ids and numbers only; the client reads the content through the regular permission check.
/// </summary>
/// <param name="AccountId">The person whose feed it is; also the group the event goes to.</param>
/// <param name="FeedSeq">The row's number in the person's feed.</param>
/// <param name="Epoch">The cell epoch <paramref name="FeedSeq"/> belongs to.</param>
[MessagePackObject]
public sealed record ActivityAddedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("feedSeq")] long FeedSeq,
    [property: Key("kind")] string Kind,
    [property: Key("conversationId")] Guid? ConversationId,
    [property: Key("messageId")] Guid? MessageId,
    [property: Key("epoch")] string Epoch);
