using MessagePack;

namespace Backroom.Modules.Realtime.Contracts;

/// <summary>
/// The person's own prefs of a conversation changed (docs/contracts/phase-2.md, "Live events" and "Server details (step 17)"), sent to that
/// person's own account group only, so their other devices adopt it. Ids and the pref values only.
/// </summary>
/// <param name="AccountId">The person whose prefs they are; also the group the event goes to.</param>
/// <param name="Epoch">Not used by prefs (they carry no sequence numbers); always <see langword="null"/>.</param>
[MessagePackObject]
public sealed record ConversationPrefsChangedPayload(
    [property: Key("orgId")] Guid OrgId,
    [property: Key("accountId")] Guid AccountId,
    [property: Key("conversationId")] Guid ConversationId,
    [property: Key("prefs")] SidebarPrefsPayload Prefs,
    [property: Key("epoch")] string? Epoch = null);
