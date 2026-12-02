namespace Backroom.Modules.Messaging.Presentation;

/// <summary>
/// The send limit (<c>Messaging:RateLimits</c>). The contract's value is the default; only Development may
/// raise it (tests and local runs that send in bulk), so a deployment cannot loosen it by configuration.
/// </summary>
internal sealed class SendRateLimitOptions
{
    public const string SectionName = "Messaging:RateLimits";

    /// <summary>The contract's limit: 20 sends per 10 seconds per account and organization (docs/contracts/phase-2.md, flow 2).</summary>
    public const int ContractSendsPerWindow = 20;

    /// <summary>The highest value in Development.</summary>
    public const int MaxSendsPerWindow = 10_000;

    /// <summary>New messages and thread replies together per account and organization in 10 seconds.</summary>
    public int SendsPerWindow { get; set; } = ContractSendsPerWindow;
}
