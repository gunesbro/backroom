namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// The file bytes of the entered organization that count toward its file quota (docs/contracts/phase-2.md, flow 12, "File quota"), for the
/// limits view of the organization's administrators. Files implements it; Organization only declares it, so Organization does not reference
/// Files. Without Files in the host (<see langword="null"/>) the view shows no usage.
/// </summary>
public interface IOrganizationFileUsage
{
    /// <summary>
    /// Used plus reserved bytes of the entered organization (completed files and the declared size of uploads still under way), or
    /// <see langword="null"/> when this host has no file accounting. The organization comes from the unit of work's context.
    /// </summary>
    Task<long?> GetCountedBytesAsync(CancellationToken cancellationToken);
}
