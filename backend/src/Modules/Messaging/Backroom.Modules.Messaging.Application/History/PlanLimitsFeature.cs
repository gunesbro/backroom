namespace Backroom.Modules.Messaging.Application.History;

/// <summary>
/// The flag <c>Features:PlanLimits</c> as Messaging reads it (docs/contracts/phase-2.md, flow 12, "Server details (step 20, history boundary)"). Off (the
/// default): no read is filtered and no boundary is computed, whatever limits are stored. On: an organization with <c>visibleHistoryDays</c> sees only the
/// messages from the boundary on, in every read path.
/// </summary>
internal sealed record PlanLimitsFeature(bool Enabled)
{
    public const string Flag = "Features:PlanLimits";
}
