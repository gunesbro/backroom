namespace Backroom.Modules.Files.Application.Uploads;

/// <summary>
/// The flag <c>Features:PlanLimits</c> as Files reads it (docs/contracts/phase-2.md, flow 12, "Server details (step 24)"). Off (the default): no
/// quota is enforced, whatever limit is stored; the counters are kept either way, so turning it on starts from correct numbers.
/// </summary>
internal sealed record FilesPlanLimitsFeature(bool Enabled)
{
    public const string Flag = "Features:PlanLimits";
}
