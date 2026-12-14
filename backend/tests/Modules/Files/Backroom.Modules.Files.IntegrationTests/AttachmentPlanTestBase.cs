using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Backroom.BuildingBlocks.Application.Organizations;
using Backroom.Modules.Organization.Contracts;
using Backroom.Testing.ClamAv;
using Backroom.Testing.Keycloak;
using Backroom.Testing.Postgres;
using Backroom.Testing.SeaweedFs;

namespace Backroom.Modules.Files.IntegrationTests;

/// <summary>An attachments cell with the plan's history boundary on; <see cref="Limits"/> are set per organization by the test, and messages are aged by SQL before anything reads their conversation.</summary>
public abstract class AttachmentPlanTestBase(PostgresDatabase database, KeycloakRealm keycloak, SeaweedFsServer storage, ClamAvServer scanner)
    : AttachmentTestBase(database, keycloak, storage, scanner)
{
    protected override IReadOnlyDictionary<string, string> CellConfiguration => new Dictionary<string, string>(base.CellConfiguration) { ["Features:PlanLimits"] = "true" };

    internal ScriptedLimits Limits { get; } = new();

    protected override void ConfigureServices(IServiceCollection services)
    {
        base.ConfigureServices(services);
        services.AddSingleton(Limits);
        services.Replace(ServiceDescriptor.Scoped<IOrganizationLimits>(provider =>
            new ScriptedLimits.Reader(provider.GetRequiredService<ScriptedLimits>(), provider.GetRequiredService<IOrganizationContext>())));
    }

    /// <summary>Makes the message (and so the time its files were shared, which the Files tab lists by) older than the 14-day window the tests set.</summary>
    protected async Task AgeAsync(Guid messageId)
    {
        await ExecuteAsync("UPDATE messaging.messages SET created_at = now() - interval '30 days' WHERE id = $1", messageId);
        await ExecuteAsync("UPDATE files.files SET shared_at = now() - interval '30 days' WHERE message_id = $1", messageId);
    }

    internal sealed class ScriptedLimits
    {
        private readonly ConcurrentDictionary<Guid, PlanLimits> _limits = new();

        public void Set(Guid organizationId, int? days, long? quotaBytes = null) => _limits[organizationId] = new PlanLimits(days, quotaBytes);

        internal sealed class Reader(ScriptedLimits script, IOrganizationContext context) : IOrganizationLimits
        {
            public Task<PlanLimits> GetAsync(CancellationToken cancellationToken) =>
                Task.FromResult(script._limits.GetValueOrDefault(context.OrganizationId ?? throw new InvalidOperationException("No organization entered."), PlanLimits.Unlimited));
        }
    }
}
