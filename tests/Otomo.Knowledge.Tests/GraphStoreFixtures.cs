using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Knowledge.Graph;
using Testcontainers.PostgreSql;

namespace Otomo.Knowledge.Tests;

public enum StoreBackend { Sqlite, Postgres }

/// <summary>A fresh knowledge graph store on SQLite (temp folder) or PostgreSQL (shared pgvector container, own database).</summary>
public sealed class TestGraphStore : IAsyncDisposable
{
    private readonly string? _dir;

    private TestGraphStore(LiteGraphKnowledgeStore store, string? dir)
    {
        Store = store;
        _dir = dir;
    }

    public LiteGraphKnowledgeStore Store { get; }

    public string? IndexDirectory => _dir is null ? null : Path.Combine(_dir, "knowledge.hnsw");

    public static async Task<TestGraphStore> CreateAsync(StoreBackend backend)
    {
        if (backend == StoreBackend.Postgres)
        {
            var server = await KnowledgePostgres.GetAsync();
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(server) { Database = "kn_" + Guid.NewGuid().ToString("N")[..12] };
            return new TestGraphStore(new LiteGraphKnowledgeStore(KnowledgeGraphConnection.Postgres(builder.ConnectionString), NullLogger<LiteGraphKnowledgeStore>.Instance), null);
        }
        var dir = Path.Combine(Path.GetTempPath(), "otomo-kn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return new TestGraphStore(new LiteGraphKnowledgeStore(KnowledgeGraphConnection.Sqlite(dir), NullLogger<LiteGraphKnowledgeStore>.Instance), dir);
    }

    public async ValueTask DisposeAsync()
    {
        await Store.DisposeAsync();
        if (_dir is not null)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_dir, recursive: true);
            }
            catch (IOException)
            {
                // Released shortly; a leftover temp folder is harmless.
            }
        }
    }
}

/// <summary>One PostgreSQL container with pgvector shared by the knowledge tests.</summary>
internal static class KnowledgePostgres
{
    private static readonly Lazy<Task<string?>> Server = new(StartAsync);

    public static async Task<string> GetAsync()
    {
        var connectionString = await Server.Value;
        if (connectionString is null && Environment.GetEnvironmentVariable("OTOMO_TESTS_REQUIRE_DOCKER") == "true")
        {
            throw new InvalidOperationException("OTOMO_TESTS_REQUIRE_DOCKER is set, but the PostgreSQL container could not start.");
        }
        Assert.SkipWhen(connectionString is null, "PostgreSQL tests need Docker, which is not available.");
        return connectionString!;
    }

    private static async Task<string?> StartAsync()
    {
        try
        {
            var container = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();
            await container.StartAsync();
            return container.GetConnectionString();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
