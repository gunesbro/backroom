using AwesomeAssertions;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Backroom.Cell.Host.UnitTests;

/// <summary>Which roles of the cell host run the cross-organization maintenance jobs (docs/adr/0010).</summary>
public sealed class CellMaintenanceRegistrationTests
{
    [Fact]
    public void AddCellModules_ForTheWorker_RegistersTheRunnerAndTheInvitationAndDeliveryJobs()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["MaintenanceJobs:ConnectionString"] = "Host=db;Username=backroom_maintenance";

        builder.AddCellModules(CellRole.Worker);

        builder.Services.Should().Contain(descriptor => descriptor.ImplementationType == typeof(MaintenanceJobRunner));
        using var provider = builder.Services.BuildServiceProvider();
        var jobs = provider.GetServices<IMaintenanceJob>().ToList();
        jobs.Select(job => job.Name).Should().BeEquivalentTo(["organization.invitation-expiry", "organization.invitation-retention", "email.delivery-stale-pending", "email.delivery-retention", "messaging.activity-retention", "messaging.reminder-due", "messaging.scheduled-retention", "messaging.poll-close"]);
        jobs.Where(job => job.Name is not ("messaging.activity-retention" or "messaging.reminder-due" or "messaging.scheduled-retention" or "messaging.poll-close")).Should().OnlyContain(job => job.BatchSize == 250);
        jobs.Single(job => job.Name == "messaging.activity-retention").BatchSize.Should().Be(1000, "the feed is the largest table the jobs clean");
        jobs.Single(job => job.Name == "messaging.reminder-due").BatchSize.Should().Be(500);
        jobs.Single(job => job.Name == "messaging.scheduled-retention").BatchSize.Should().Be(1000);
        jobs.Single(job => job.Name == "messaging.poll-close").BatchSize.Should().Be(200);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public void AddCellModules_ForTheWorker_RegistersTheThumbnailJobOnlyWithFilesAndAttachments(bool files, bool attachments, bool registered)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["MaintenanceJobs:ConnectionString"] = "Host=db;Username=backroom_maintenance";
        builder.Configuration["Features:Files"] = files ? "true" : "false";
        builder.Configuration["Features:Attachments"] = attachments ? "true" : "false";

        builder.AddCellModules(CellRole.Worker);

        builder.Services.Any(descriptor => descriptor.ServiceType == typeof(IMaintenanceJob) && descriptor.ImplementationType?.Name == "ThumbnailJob").Should().Be(registered);
    }

    [Fact]
    public void AddCellModules_ForTheApiRole_RegistersNoRunnerAndNoJobs()
    {
        var builder = WebApplication.CreateBuilder();

        builder.AddCellModules(CellRole.App);

        builder.Services.Should().NotContain(descriptor => descriptor.ImplementationType == typeof(MaintenanceJobRunner));
        builder.Services.Should().NotContain(descriptor => descriptor.ServiceType == typeof(IMaintenanceJob));
    }

    [Theory]
    [InlineData(true, CellRole.Worker, true)]
    [InlineData(false, CellRole.Worker, false)]
    [InlineData(true, CellRole.App, false)]
    public void AddCellModules_WithTheActivityFeedFlag_RegistersTheFeedWriterOnlyInTheWorker(bool flag, CellRole role, bool registered)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["MaintenanceJobs:ConnectionString"] = "Host=db;Username=backroom_maintenance";
        builder.Configuration["Features:ActivityFeed"] = flag ? "true" : "false";

        builder.AddCellModules(role);

        builder.Services.Any(descriptor => descriptor.ServiceType.Name == "MessagePostedFeedHandler").Should().Be(registered);
    }
}
