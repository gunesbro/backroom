namespace Backroom.Modules.Messaging.Application.ReadStates;

/// <summary>
/// The flag <c>Features:ReadState</c> (docs/contracts/phase-2.md, flow 3 "Read state" and flow 2 "Seen"). Off (the default): the read
/// state, mark all read and seen routes answer <c>404 messaging.read_state_unavailable</c>, the conversation list carries no read state, and
/// a send does not touch read state; stored rows stay. It stays off until the web shows unread counts; then it is turned on and removed.
/// Not in the contract's flag list.
/// </summary>
internal sealed record ReadStateFeature(bool Enabled)
{
    public const string Flag = "Features:ReadState";
}
