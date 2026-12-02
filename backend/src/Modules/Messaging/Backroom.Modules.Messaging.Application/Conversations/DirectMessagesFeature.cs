namespace Backroom.Modules.Messaging.Application.Conversations;

/// <summary>
/// The flag <c>Features:DirectMessages</c> (docs/contracts/phase-2.md, flow 1 "DMs" and "Group DMs", "Server details (step 8)"). Off (the default
/// outside development until the gate passes): <c>POST .../dms</c> and the conversion of a group DM answer
/// <c>404 messaging.direct_messages_unavailable</c>, and no read carries <c>participantAccountIds</c>; stored DMs stay.
/// </summary>
internal sealed record DirectMessagesFeature(bool Enabled)
{
    public const string Flag = "Features:DirectMessages";
}
