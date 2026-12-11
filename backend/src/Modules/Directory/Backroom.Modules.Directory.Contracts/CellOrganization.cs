namespace Backroom.Modules.Directory.Contracts;

/// <summary>
/// An organization assigned to a cell, as <c>FullSync</c> reports it. <paramref name="Limits"/> is set once operations have set
/// its plan limits (version at least 1).
/// </summary>
public sealed record CellOrganization(Guid OrganizationId, string Name, OrganizationLimits? Limits = null);
