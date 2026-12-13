namespace Backroom.Modules.Organization.Contracts;

/// <summary>
/// A module's step when an organization is provisioned (docs/contracts/phase-2.md, flow 12: Files creates the organization's quota row). Runs in
/// the provisioning's unit of work, which is already in the new organization, right after the organization and its owner were created (never for a
/// repeated provisioning), so it must be idempotent. Organization calls every registered hook and references none of them.
/// </summary>
public interface IOrganizationProvisionedHook
{
    Task OnProvisionedAsync(Guid organizationId, CancellationToken cancellationToken);
}
