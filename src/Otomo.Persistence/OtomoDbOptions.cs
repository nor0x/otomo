using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Otomo.Persistence.Conventions;
using Otomo.Persistence.Interceptors;

namespace Otomo.Persistence;

/// <summary>Configures EF Core for the selected provider (spec 02 §6).</summary>
public static class OtomoDbOptions
{
    public const string SqliteMigrationsAssembly = "Otomo.Persistence.Sqlite";
    public const string PostgresMigrationsAssembly = "Otomo.Persistence.Postgres";

    public static string ResolveConnectionString(DatabaseOptions options, OtomoDataPaths? paths)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrWhiteSpace(options.ConnectionString))
        {
            return options.ConnectionString;
        }
        return options.Provider switch
        {
            DatabaseProvider.Sqlite when paths is not null => $"Data Source={paths.DatabaseFile}",
            DatabaseProvider.Sqlite => "Data Source=otomo.db",
            _ => throw new InvalidOperationException("Otomo:Database:ConnectionString is required for PostgreSQL."),
        };
    }

    public static DbContextOptionsBuilder Configure(DbContextOptionsBuilder builder, DatabaseOptions options, OtomoDataPaths? paths)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        var connectionString = ResolveConnectionString(options, paths);
        switch (options.Provider)
        {
            case DatabaseProvider.Sqlite:
                builder.UseSqlite(connectionString, x => x.MigrationsAssembly(SqliteMigrationsAssembly));
                builder.AddInterceptors(SqlitePragmaInterceptor.Instance);
                // SQLite changes a column by rebuilding its table, which turns foreign keys off outside the migration's
                // transaction (spec 28's nullable sandboxes.agent_id is the first). EF's rebuild is the supported path.
                builder.ConfigureWarnings(w => w.Ignore(RelationalEventId.NonTransactionalMigrationOperationWarning));
                break;
            case DatabaseProvider.Postgres:
                builder.UseNpgsql(connectionString, x => x.MigrationsAssembly(PostgresMigrationsAssembly));
                break;
            default:
                throw new InvalidOperationException($"Unknown database provider {options.Provider}.");
        }
        builder.UseSnakeCaseNamingConvention();
        builder.ReplaceService<IModelCacheKeyFactory, ProviderModelCacheKeyFactory>();
        return builder;
    }
}
