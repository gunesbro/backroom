namespace Backroom.Modules.Messaging.Application.Threads;

/// <summary>
/// The flag <c>Features:Threads</c> (docs/contracts/phase-2.md, "Decisions in this contract", 27; flow 1 "Threads"). Off (the default outside
/// development until the gate passes): replying in a thread, the followed threads list and follow and unfollow answer
/// <c>404 messaging.threads_unavailable</c>, and reads carry no <c>thread</c> or <c>broadcastOf</c>; stored threads stay.
/// </summary>
internal sealed record ThreadsFeature(bool Enabled)
{
    public const string Flag = "Features:Threads";
}
