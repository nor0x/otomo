using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Otomo.Knowledge;
using Otomo.Knowledge.Graph;
using Otomo.Knowledge.Retrieval;
using Otomo.Persistence;

namespace Otomo.Server.Knowledge;

/// <summary>Registers the knowledge area (spec 11): options and the LiteGraph store on the configured backend.</summary>
internal static class KnowledgeHosting
{
    public const string DefaultPostgresDatabase = "otomo_knowledge";

    public static IServiceCollection AddOtomoKnowledge(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KnowledgeOptions>().Bind(configuration.GetSection(KnowledgeOptions.Section));
        services.AddSingleton<IKnowledgeGraphStore>(sp => new LiteGraphKnowledgeStore(
            ResolveConnection(sp.GetRequiredService<IOptions<KnowledgeOptions>>().Value, sp.GetRequiredService<IOptions<DatabaseOptions>>().Value, sp.GetRequiredService<OtomoDataPaths>()),
            sp.GetRequiredService<ILogger<LiteGraphKnowledgeStore>>()));
        services.AddSingleton<KnowledgeRetriever>();
        services.AddScoped<KnowledgeService>();
        services.AddScoped<IKnowledgeService>(sp => sp.GetRequiredService<KnowledgeService>());
        return services;
    }

    /// <summary>
    /// <c>Otomo:Knowledge:Backend</c> defaults to the main database's provider (D7): SQLite <c>DataDir/knowledge.db</c>, or
    /// database <c>otomo_knowledge</c> on the main PostgreSQL server unless <c>Otomo:Knowledge:ConnectionString</c> names one.
    /// </summary>
    public static KnowledgeGraphConnection ResolveConnection(KnowledgeOptions knowledge, DatabaseOptions database, OtomoDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(knowledge);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(paths);
        var backend = knowledge.Backend ?? (database.Provider == DatabaseProvider.Postgres ? KnowledgeBackend.Postgres : KnowledgeBackend.Sqlite);
        if (backend == KnowledgeBackend.Sqlite)
        {
            return KnowledgeGraphConnection.Sqlite(paths.Root);
        }
        if (!string.IsNullOrWhiteSpace(knowledge.ConnectionString))
        {
            return KnowledgeGraphConnection.Postgres(knowledge.ConnectionString, paths.Root);
        }
        if (database.Provider != DatabaseProvider.Postgres || string.IsNullOrWhiteSpace(database.ConnectionString))
        {
            throw new InvalidOperationException("The PostgreSQL knowledge backend needs Otomo:Knowledge:ConnectionString when the main database is not PostgreSQL.");
        }
        return KnowledgeGraphConnection.Postgres(new NpgsqlConnectionStringBuilder(database.ConnectionString) { Database = DefaultPostgresDatabase }.ConnectionString, paths.Root);
    }
}
