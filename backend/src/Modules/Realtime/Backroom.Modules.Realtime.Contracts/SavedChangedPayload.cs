using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The person's saved messages or a reminder changed (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"): sent to
/// their own account group only, so their other devices follow. Ids only; clients refetch the saved list or the message.
/// </summary>
[MessagePackObject]
public sealed record SavedChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("messageId")] Guid MessageId);
