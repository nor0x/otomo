using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Persistence.Interceptors;
using Otomo.TestKit;
using Testcontainers.PostgreSql;

namespace Otomo.Persistence.Tests;

/// <summary>
/// A migrated, empty database for one test: SQLite in a temp folder, or a fresh database in a shared
/// PostgreSQL container (skipped when Docker is not available).
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly string? _tempDir;

    private TestDatabase(DatabaseProvider provider, string connectionString, string? tempDir)
    {
        Provider = provider;
        ConnectionString = connectionString;
        _tempDir = tempDir;
        Options = new DatabaseOptions { Provider = provider, ConnectionString = connectionString };
    }

    public DatabaseProvider Provider { get; }
    public string ConnectionString { get; }
    public DatabaseOptions Options { get; }
    public FakeTimeProvider Clock { get; } = TestClock.Create();

    public static TheoryData<DatabaseProvider> Providers => [DatabaseProvider.Sqlite, DatabaseProvider.Postgres];

    public static async Task<TestDatabase> CreateAsync(DatabaseProvider provider, bool migrate = true)
    {
        TestDatabase database;
        if (provider == DatabaseProvider.Sqlite)
        {
            var dir = Directory.CreateTempSubdirectory("otomo-test-").FullName;
            database = new TestDatabase(provider, $"Data Source={Path.Combine(dir, "otomo.db")};Pooling=False", dir);
        }
        else
        {
            var server = await PostgresServer.GetAsync();
            var name = "otomo_" + Guid.NewGuid().ToString("N");
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(server) { Database = name };
            database = new TestDatabase(provider, builder.ConnectionString, null);
        }
        if (migrate)
        {
            await using var db = database.CreateContext();
            await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        }
        return database;
    }

    public OtomoDbContext CreateContext(IWorkspaceContext? workspace = null)
    {
        var builder = new DbContextOptionsBuilder<OtomoDbContext>();
        OtomoDbOptions.Configure(builder, Options, paths: null);
        builder.AddInterceptors(new AuditSaveChangesInterceptor(Clock));
        return new OtomoDbContext(builder.Options, workspace ?? FixedWorkspaceContext.System);
    }

    /// <summary>Inserts a workspace row so workspace-scoped rows can reference it.</summary>
    public async Task<Guid> AddWorkspaceAsync(Guid? id = null)
    {
        await using var db = CreateContext();
        var workspace = new Core.Entities.Workspace { Id = id ?? Guid.CreateVersion7(), Slug = Guid.NewGuid().ToString("N")[..12] };
        db.Workspaces.Add(workspace);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return workspace.Id;
    }

    public Task<Guid> AddDefaultWorkspaceAsync() => AddWorkspaceAsync(WellKnownIds.DefaultWorkspace);

    public async ValueTask DisposeAsync()
    {
        if (Provider == DatabaseProvider.Postgres)
        {
            await using var db = CreateContext();
            await db.Database.EnsureDeletedAsync();
        }
        if (_tempDir is not null)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // The OS releases the file shortly; leaving a temp folder is harmless.
            }
        }
    }
}

/// <summary>One PostgreSQL container (with pgvector, for spec 11) shared by all tests in the run.</summary>
internal static class PostgresServer
{
    private static readonly Lazy<Task<string?>> Server = new(StartAsync);

    public static async Task<string> GetAsync()
    {
        var connectionString = await Server.Value;
        // CI sets this on Linux so a broken Docker setup fails the run instead of skipping silently.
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
