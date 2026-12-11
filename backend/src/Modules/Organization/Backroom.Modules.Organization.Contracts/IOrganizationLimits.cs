namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// Reads the plan limits of the entered organization, for the modules that enforce them (Messaging: the history boundary; Files: the
/// quota). The organization comes from the unit of work's context, never from an argument, so a caller cannot ask for another organization.
/// The answer may be up to <see cref="MaxStaleness"/> old: it is cached per node (bounded, with an expiry) and only the node that applied
/// a change drops its copy at once, so the other nodes follow within the expiry.
/// </summary>
public interface IOrganizationLimits
{
    /// <summary>The longest a cached answer is kept.</summary>
    public static readonly TimeSpan MaxStaleness = TimeSpan.FromSeconds(30);

    /// <summary>The limits of the entered organization; unlimited when the organization has none (or this cell does not know it).</summary>
    Task<PlanLimits> GetAsync(CancellationToken cancellationToken);
}
