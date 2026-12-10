using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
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
    /// The host registers <see cref="IWorkspaceContext"/> (a system context is used if it does not).
    /// </summary>
    public static IServiceCollection AddOtomoPersistence(this IServiceCollection services, IConfiguration configuration, OtomoDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(paths);
        services.AddOptions<DatabaseOptions>().Bind(configuration.GetSection(DatabaseOptions.Section)).ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(paths);
        services.TryAddScoped<IWorkspaceContext>(_ => FixedWorkspaceContext.System);
        services.TryAddSingleton<AuditSaveChangesInterceptor>();

        services.AddDbContext<OtomoDbContext>((sp, options) =>
        {
            OtomoDbOptions.Configure(options, sp.GetRequiredService<IOptions<DatabaseOptions>>().Value, paths);
            options.AddInterceptors(sp.GetRequiredService<AuditSaveChangesInterceptor>());
        });

        services.AddDataProtection()
            .SetApplicationName("otomo")
            .PersistKeysToFileSystem(new DirectoryInfo(paths.Keys));

        services.TryAddSingleton<IBlobStore>(_ => new LocalDiskBlobStore(paths.Blobs));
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
