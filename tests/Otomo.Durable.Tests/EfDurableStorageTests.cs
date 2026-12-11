using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core.Abstractions;
using Otomo.Durable.EntityFrameworkCore;
using Otomo.Persistence;
using Testcontainers.PostgreSql;

namespace Otomo.Durable.Tests;

/// <summary>
/// A migrated otomo database for one test with <see cref="EfDurableStorage{TContext}"/> on it: SQLite in a temp folder, or a
/// fresh database in a shared PostgreSQL container (skipped without Docker).
/// </summary>
internal sealed class EfStorageDatabase : IAsyncDisposable
{
    private readonly string? _tempDir;

    private EfStorageDatabase(DatabaseProvider provider, string connectionString, string? tempDir, TimeProvider time)
    {
        _tempDir = tempDir;
        Options = new DatabaseOptions { Provider = provider, ConnectionString = connectionString };
        Services = new ServiceCollection()
            .AddSingleton(time)
            .AddScoped<IWorkspaceContext>(_ => FixedWorkspaceContext.System)
            .AddDbContext<OtomoDbContext>(o => OtomoDbOptions.Configure(o, Options, paths: null))
            .AddEfDurableStorage<OtomoDbContext>()
            .BuildServiceProvider();
    }

    public DatabaseOptions Options { get; }

    public ServiceProvider Services { get; }

    public IDurableStorage Storage => Services.GetRequiredService<IDurableStorage>();

    public static async Task<EfStorageDatabase> CreateAsync(DatabaseProvider provider, TimeProvider time)
    {
        EfStorageDatabase database;
        if (provider == DatabaseProvider.Sqlite)
        {
            var dir = Directory.CreateTempSubdirectory("otomo-durable-").FullName;
            database = new EfStorageDatabase(provider, $"Data Source={Path.Combine(dir, "otomo.db")};Pooling=False", dir, time);
        }
        else
        {
            var server = await PostgresServer.GetAsync();
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(server) { Database = "otomo_" + Guid.NewGuid().ToString("N") };
            database = new EfStorageDatabase(provider, builder.ConnectionString, null, time);
        }
        await using var scope = database.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OtomoDbContext>().Database.MigrateAsync(TestContext.Current.CancellationToken);
        return database;
    }

    public async ValueTask DisposeAsync()
    {
        if (Options.Provider == DatabaseProvider.Postgres)
        {
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OtomoDbContext>().Database.EnsureDeletedAsync();
        }
        await Services.DisposeAsync();
        if (_tempDir is not null)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // The OS releases the file shortly; a leftover temp folder is harmless.
            }
        }
    }
}

/// <summary>One PostgreSQL container shared by the tests of this assembly.</summary>
internal static class PostgresServer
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

public sealed class SqliteDurableStorageTests : DurableStorageConformanceTests
{
    protected override async Task<StorageHandle> CreateAsync(FakeTimeProvider clock)
    {
        var db = await EfStorageDatabase.CreateAsync(DatabaseProvider.Sqlite, clock);
        return new StorageHandle(db.Storage, db.DisposeAsync);
    }
}

public sealed class PostgresDurableStorageTests : DurableStorageConformanceTests
{
    protected override async Task<StorageHandle> CreateAsync(FakeTimeProvider clock)
    {
        var db = await EfStorageDatabase.CreateAsync(DatabaseProvider.Postgres, clock);
        return new StorageHandle(db.Storage, db.DisposeAsync);
    }
}
