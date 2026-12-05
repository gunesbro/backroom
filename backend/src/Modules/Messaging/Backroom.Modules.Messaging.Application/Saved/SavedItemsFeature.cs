namespace Backroom.Modules.Messaging.Application.Saved;

/// <summary>
/// The flag <c>Features:SavedItems</c> (docs/contracts/phase-2.md, "Server details (step 18, saved and reminders)"). Off (the default outside
/// development until the gate passes): the saved routes answer <c>404 messaging.saved_items_unavailable</c>, message reads carry no <c>saved</c>,
/// the reminder job claims nothing; stored rows stay.
/// </summary>
internal sealed record SavedItemsFeature(bool Enabled)
{
    public const string Flag = "Features:SavedItems";
}
