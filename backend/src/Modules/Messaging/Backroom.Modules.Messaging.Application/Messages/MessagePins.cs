namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>
/// The flag <c>Features:MessagePins</c> (docs/contracts/phase-2.md, flow 2 "Pins and saved messages"). Off (the default): the pin
/// endpoints answer <c>404 messaging.pins_unavailable</c> as if they did not exist; stored pins stay. It stays off until the web shows
/// the Pinned tab; then it is turned on and removed. Not in the contract's flag list.
/// </summary>
internal sealed record MessagePins(bool Enabled)
{
    public const string Flag = "Features:MessagePins";
}
