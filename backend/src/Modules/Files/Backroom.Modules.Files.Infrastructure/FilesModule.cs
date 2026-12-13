using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Backroom.BuildingBlocks.Application.Identifiers;
using Backroom.BuildingBlocks.Infrastructure.Messaging;
using Backroom.BuildingBlocks.Infrastructure.Persistence;
using Backroom.Modules.Files.Application.Access;
using Backroom.BuildingBlocks.Infrastructure.Maintenance;
using Backroom.Modules.Files.Application.Scanning;
using Backroom.Modules.Files.Application.Tabs;
using Backroom.Modules.Files.Application.Storage;
using Backroom.Modules.Files.Application.Thumbnails;
using Backroom.Modules.Files.Application.Uploads;
using Backroom.Modules.Files.Contracts;
using Backroom.Modules.Organization.Contracts;
using Backroom.Modules.Files.Infrastructure.Cleanup;
using Backroom.Modules.Files.Infrastructure.Scanning;
using Backroom.Modules.Files.Infrastructure.Storage;
using Backroom.Modules.Files.Infrastructure.Thumbnails;

namespace Backroom.Modules.Files.Infrastructure;

public static class FilesModule
{
    /// <summary>The module's organization-scoped schema, for the migrator.</summary>
    public static IServiceCollection AddFilesDatabase(this IServiceCollection services)
    {
        return services.AddModuleDbContext<FilesDbContext>(FilesDbContext.Schema, organizationScoped: true);
    }

    /// <summary>
    /// Uploads, completion and signed downloads over the cell's S3-compatible storage. Needs the database session and
    /// Messaging's <c>IConversationReadAccess</c> and <c>IMessageFileAccess</c> (<c>AddMessaging</c>). The returned builder
    /// binds <see cref="S3StorageOptions"/>, checked at startup (<see cref="S3StorageOptionsValidator"/>): a missing
    /// key stops the service.
    /// </summary>
    public static OptionsBuilder<S3StorageOptions> AddFiles(this IServiceCollection services)
    {
        services.AddFilesDatabase();
        services.AddFileQuota();
        services.AddOutbox();
        services.Configure<OutboxRelayOptions>(options =>
        {
            if (!options.Schemas.Contains(FilesDbContext.Schema, StringComparer.Ordinal))
            {
                options.Schemas.Add(FilesDbContext.Schema);
            }
        });
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IIdGenerator>(provider => new UuidV7IdGenerator(provider.GetRequiredService<TimeProvider>()));

        var storage = services.AddFileStorage();
        services.AddHostedService<DevelopmentBucketCreator>();

        services.TryAddScoped<IFileStore, FileStore>();
        services.TryAddScoped<FileAccessCheck>();
        services.TryAddScoped<IUploadLimitStore, UploadLimitStore>();
        services.TryAddScoped<UploadBrakes>();
        services.TryAddScoped<FileService>();
        // The conversation Files tab (Phase 2 step 25), behind Features:Attachments (read once, like the other flags).
        services.TryAddSingleton(provider => new ConversationFilesFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[ConversationFilesFeature.Flag], out var enabled) && enabled));
        services.TryAddScoped<IConversationFileStore, ConversationFileStore>();
        services.TryAddScoped<ConversationFileService>();
        // Messaging registers a fallback that refuses (the flag is off); with files on this one replaces it, whichever module registered first.
        services.Replace(ServiceDescriptor.Scoped<IFileAttachments, FileAttachments>());
        return storage;
    }

    /// <summary>
    /// The malware scan of completed uploads, for the worker role: the scan job (maintenance role, docs/adr/0010) over the
    /// cell's storage and the ClamAV daemon (<c>Files:Scanner</c>, checked at startup). Needs <c>AddMaintenanceJobRunner</c>.
    /// The returned builder binds <see cref="S3StorageOptions"/> like <see cref="AddFiles"/>.
    /// </summary>
    public static OptionsBuilder<S3StorageOptions> AddFileScanning(this IServiceCollection services)
    {
        services.AddFilesDatabase();
        services.AddFileQuota();
        // Messaging's consumer in the worker reads the files a message carries (Phase 2 step 22).
        services.TryAddScoped<IFileStore, FileStore>();
        services.Replace(ServiceDescriptor.Scoped<IFileAttachments, FileAttachments>());
        var storage = services.AddFileStorage();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ClamAvOptions>, ClamAvOptionsValidator>());
        services.AddOptions<ClamAvOptions>().BindConfiguration(ClamAvOptions.SectionName).ValidateOnStart();
        services.TryAddSingleton<IFileScanner, ClamAvScanner>();
        services.AddMaintenanceJob<FileScanJob>();
        // Unattached uploads expire after 24 hours and the objects of deleted and expired files go within the hour (Phase 2 step 22).
        services.AddMaintenanceJob<FileUploadExpiryJob>();
        services.AddMaintenanceJob<FileObjectPurgeJob>();
        // The worker relays the module's outbox (files.file-deleted.v1).
        services.Configure<OutboxRelayOptions>(options =>
        {
            if (!options.Schemas.Contains(FilesDbContext.Schema, StringComparer.Ordinal))
            {
                options.Schemas.Add(FilesDbContext.Schema);
            }
        });
        return storage;
    }

    /// <summary>
    /// The thumbnails of image files (Phase 2 step 25), for the worker role, behind <c>Features:Attachments</c> (the host decides): the thumbnail job (maintenance role, docs/adr/0010) and its decoder.
    /// Needs <see cref="AddFileScanning"/> (storage and the maintenance runner). The migrate role never gets it: it needs neither storage nor a decoder.
    /// </summary>
    public static IServiceCollection AddFileThumbnails(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IThumbnailGenerator, SkiaThumbnailGenerator>();
        services.AddMaintenanceJob<ThumbnailJob>();
        return services;
    }

    /// <summary>
    /// The file quota's accounting (docs/contracts/phase-2.md, flow 12): the counters, the usage Organization shows, the row created when an organization is
    /// provisioned and the personal data source. Needs the database session and the organization context, so never in the migrate role (the hosts call it in the app and worker roles, whether or not Features:Files is on, so an organization provisioned by the worker gets its quota row). The quota itself is enforced only with <c>Features:PlanLimits</c>; the counters are kept either way.
    /// </summary>
    public static IServiceCollection AddFileQuota(this IServiceCollection services)
    {
        services.TryAddScoped<IFileQuotaStore, FileQuotaStore>();
        services.TryAddSingleton(provider => new FilesPlanLimitsFeature(bool.TryParse(provider.GetRequiredService<IConfiguration>()[FilesPlanLimitsFeature.Flag], out var enabled) && enabled));
        services.TryAddScoped<FileQuotaPolicy>();
        services.Replace(ServiceDescriptor.Scoped<IOrganizationFileUsage, FileUsageReader>());
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IOrganizationProvisionedHook, FileUsageProvisioning>());
        services.TryAddScoped<IPersonalDataSource, PersonalDataSource>();
        return services;
    }

    private static OptionsBuilder<S3StorageOptions> AddFileStorage(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // The SDK retries and times out on its own (S3StorageOptions); the hosts' default resilience handler would
        // multiply its attempts while a completion holds a pooled database connection.
        // Experimental API (EXTEXP0001); if it changes, the completion budget in FileService still bounds the time.
#pragma warning disable EXTEXP0001
        services.AddHttpClient(S3FileStorage.HttpClientName).RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<S3StorageOptions>, S3StorageOptionsValidator>());
        services.TryAddSingleton<S3FileStorage>();
        services.TryAddSingleton<IFileStorageProvider, CellFileStorageProvider>();
        return services.AddOptions<S3StorageOptions>().ValidateOnStart();
    }
}
