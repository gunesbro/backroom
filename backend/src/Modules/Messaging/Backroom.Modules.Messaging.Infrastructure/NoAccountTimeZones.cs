using Backroom.Modules.Presence.Contracts;

namespace Backroom.Modules.Messaging.Infrastructure;

/// <summary>The fallback of a host that does not register Presence: no zone is known, so nobody is warned (docs/contracts/phase-2.md, "Server details (step 18)"). Presence replaces it.</summary>
internal sealed class NoAccountTimeZones : IAccountTimeZones
{
    public Task<IReadOnlyDictionary<Guid, string>> ReadAsync(IReadOnlyCollection<Guid> accountIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
}
