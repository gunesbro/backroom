using System.Security.Cryptography;
using AwesomeAssertions;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Backroom.Cell.Host.UnitTests;

/// <summary>
/// The service provider of every cell role can be built with every registration checked (the container's own validation at build, which a started host
/// does too): a service whose dependencies the role does not register stops the role at startup, and the end-to-end run is the only other place that
/// would show it. No database, no Docker.
/// </summary>
public sealed class CellServiceValidationTests
{
    private static readonly ServiceProviderOptions s_strict = new() { ValidateOnBuild = true, ValidateScopes = true };

    [Fact]
    public void MigrateRole_BuildsWithEveryRegistrationResolvable()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddCellDatabases();
        builder.Services.AddDatabaseMigrations(allowBootstrap: false).BindConfiguration(DatabaseMigrationOptions.SectionName);

        builder.ConfigureContainer(new DefaultServiceProviderFactory(s_strict));

        // The migrate role gets no worker service: no maintenance job (the thumbnail job among them), no image decoder, no storage.
        builder.Services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IMaintenanceJob));
        builder.Services.Should().NotContain(descriptor => descriptor.ServiceType.Name == "IFileStorageProvider" || descriptor.ServiceType.Name == "IThumbnailGenerator");

        var build = () => builder.Build().Dispose();

        build.Should().NotThrow();
    }

    /// <summary>Thumbnails come with attachments (Features:Files and Features:Attachments, Phase 2 step 25): both worker and app roles build with them on, and with attachments on but files off.</summary>
    [Theory]
    [InlineData(CellRole.App, true, true)]
    [InlineData(CellRole.Worker, true, true)]
    [InlineData(CellRole.App, true, false)]
    [InlineData(CellRole.Worker, true, false)]
    [InlineData(CellRole.Worker, false, true)]
    public void ServingRoles_WithThumbnails_BuildWithEveryRegistrationResolvable(CellRole role, bool files, bool attachments)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Cell:Id"] = "validation-test",
            ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Username=nobody;Password=none;Database=none;Timeout=1",
            ["Valkey:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100",
            ["Organization:InvitationKeys:CurrentVersion"] = "1",
            ["Organization:InvitationKeys:Keys:1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Authentication:Authority"] = "http://localhost:9/realms/backroom",
            ["MaintenanceJobs:ConnectionString"] = "Host=db;Username=backroom_maintenance",
            ["Features:Files"] = files ? "true" : "false",
            ["Features:Attachments"] = attachments ? "true" : "false",
        });
        builder.Host.UseDefaultServiceProvider(options => { options.ValidateOnBuild = true; options.ValidateScopes = true; });

        var build = () => { _ = CellApp.Build(builder, role); };

        build.Should().NotThrow();
    }

    [Theory]
    [InlineData(CellRole.App, false, false)]
    [InlineData(CellRole.App, true, false)]
    [InlineData(CellRole.App, true, true)]
    [InlineData(CellRole.App, false, true)]
    [InlineData(CellRole.Worker, false, false)]
    [InlineData(CellRole.Worker, true, false)]
    [InlineData(CellRole.Worker, true, true)]
    [InlineData(CellRole.Worker, false, true)]
    public void ServingRoles_BuildWithEveryRegistrationResolvable(CellRole role, bool files, bool planLimits)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Cell:Id"] = "validation-test",
            ["Database:ConnectionString"] = "Host=127.0.0.1;Port=1;Username=nobody;Password=none;Database=none;Timeout=1",
            ["Valkey:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100",
            ["Organization:InvitationKeys:CurrentVersion"] = "1",
            ["Organization:InvitationKeys:Keys:1"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            ["Authentication:Authority"] = "http://localhost:9/realms/backroom",
            ["MaintenanceJobs:ConnectionString"] = "Host=db;Username=backroom_maintenance",
            ["Features:Files"] = files ? "true" : "false",
            ["Features:PlanLimits"] = planLimits ? "true" : "false",
        });
        builder.Host.UseDefaultServiceProvider(options => { options.ValidateOnBuild = true; options.ValidateScopes = true; });

        // The same registration as Program: the host's own services, the session and the modules of the role.
        var build = () => { _ = CellApp.Build(builder, role); };

        build.Should().NotThrow();
    }
}
