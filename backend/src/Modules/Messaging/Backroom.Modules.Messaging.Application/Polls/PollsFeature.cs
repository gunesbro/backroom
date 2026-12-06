namespace Backroom.Modules.Messaging.Application.Polls;

/// <summary>
/// The flag <c>Features:Polls</c> (docs/contracts/phase-2.md, flow 4 "Polls" and "Server details (step 19, polls)"). Off (the default outside
/// development until the gate passes): the poll routes answer <c>404 messaging.polls_unavailable</c> as if they did not exist, message reads carry
/// no poll <c>kind</c> unless the threads flag shows kinds anyway; stored rows stay.
/// </summary>
internal sealed record PollsFeature(bool Enabled)
{
    public const string Flag = "Features:Polls";
}
