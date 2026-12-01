namespace Backroom.Modules.Messaging.Application.Messages;

/// <summary>Who pinned a message and when (docs/contracts/phase-2.md, flow 2 "Pins and saved messages", owner decision of 2026-11-30).</summary>
internal sealed record MessagePin(Guid By, DateTimeOffset At);

/// <summary>
/// The pin state a message read carries: <see cref="Pin"/> is <see langword="null"/> when the message is not pinned (a tombstone never is).
/// A message without a <see cref="PinState"/> at all (<see cref="MessageEntry.Pinned"/> null) means the pins flag is off and the field is absent.
/// </summary>
internal sealed record PinState(MessagePin? Pin)
{
    public static PinState NotPinned { get; } = new(Pin: null);
}
