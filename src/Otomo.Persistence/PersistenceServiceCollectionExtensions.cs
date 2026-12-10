using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core.Abstractions;
using Otomo.Persistence.Files;
using Otomo.Persistence.Interceptors;
using Otomo.Persistence.References;
using Otomo.Persistence.Secrets;
using Otomo.Persistence.Startup;

namespace Otomo.Persistence;

public static class PersistenceServiceCollectionExtensions
{
    /// <summary>
    /// Registers the database, blob store, file service, secret store, reference guard and initializer.
    /// The host registers <see cref="IWorkspaceContext"/> (a system context is used if it does not) and, when
    /// <paramref name="paths"/> is null, <see cref="OtomoDataPaths"/>.
    /// </summary>
    public static IServiceCollection AddOtomoPersistence(this IServiceCollection services, IConfiguration configuration, OtomoDataPaths? paths = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.AddOptions<DatabaseOptions>().Bind(configuration.GetSection(DatabaseOptions.Section)).ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        if (paths is not null)
        {
            services.TryAddSingleton(paths);
        }
        services.TryAddScoped<IWorkspaceContext>(_ => FixedWorkspaceContext.System);
        services.TryAddSingleton<AuditSaveChangesInterceptor>();

        services.AddDbContext<OtomoDbContext>((sp, options) =>
        {
            OtomoDbOptions.Configure(options, sp.GetRequiredService<IOptions<DatabaseOptions>>().Value, sp.GetRequiredService<OtomoDataPaths>());
            options.AddInterceptors(sp.GetRequiredService<AuditSaveChangesInterceptor>());
        });

        // Key ring in DataDir/keys, resolved lazily so the data folder can come from configuration.
        services.AddDataProtection().SetApplicationName("otomo");
        services.AddOptions<KeyManagementOptions>().Configure<OtomoDataPaths, ILoggerFactory>((options, dataPaths, loggers) =>
            options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(dataPaths.Keys), loggers));

        services.TryAddSingleton<IBlobStore>(sp => new LocalDiskBlobStore(sp.GetRequiredService<OtomoDataPaths>().Blobs));
        services.TryAddScoped<IFileService, FileService>();
        services.TryAddScoped<BlobGarbageCollector>();
        services.TryAddScoped<ReferenceGuard>();
        services.TryAddScoped<IReferenceGuard>(sp => sp.GetRequiredService<ReferenceGuard>());
        services.TryAddScoped<ISecretStore, DataProtectionSecretStore>();

        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISeedContributor, DefaultWorkspaceSeed>());
        services.TryAddSingleton<DatabaseInitializer>();
        return services;
    }
}
