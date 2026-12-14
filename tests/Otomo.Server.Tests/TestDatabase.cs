using System.Diagnostics;
using Npgsql;
using Otomo.Persistence;
using Otomo.Sandbox.Tests;

namespace Otomo.Server.Tests;

/// <summary>
/// The database for a test that runs on both providers: the app's own SQLite file, or a fresh database in one PostgreSQL
/// container shared by the run (skipped without Docker, failing instead with <c>OTOMO_TESTS_REQUIRE_DOCKER=true</c>).
/// The container is started with the <c>docker</c> CLI: Testcontainers brings its own Docker.DotNet, which replaces the
/// sandbox's version in this test project and breaks the Docker sandbox tests.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private const string Image = "pgvector/pgvector:pg17";
    private const string Password = "otomo-test";

    private static readonly Lazy<Task<string?>> Server = new(StartAsync);

    private TestDatabase(DatabaseProvider provider, string? connectionString)
    {
        Provider = provider;
        ConnectionString = connectionString;
    }

    public static TheoryData<DatabaseProvider> Providers => [DatabaseProvider.Sqlite, DatabaseProvider.Postgres];

    public DatabaseProvider Provider { get; }

    /// <summary>The PostgreSQL connection string; null for SQLite, where the app factory brings its own file.</summary>
    public string? ConnectionString { get; }

    public static async Task<TestDatabase> CreateAsync(DatabaseProvider provider)
    {
        if (provider == DatabaseProvider.Sqlite)
        {
            return new TestDatabase(provider, null);
        }
        await DockerTestEngine.RequireAsync();
        var server = await Server.Value ?? throw new InvalidOperationException("The PostgreSQL test container did not start.");
        // The app creates the database when it migrates on startup.
        var builder = new NpgsqlConnectionStringBuilder(server) { Database = "otomo_" + Guid.NewGuid().ToString("N") };
        return new TestDatabase(provider, builder.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        if (ConnectionString is null)
        {
            return;
        }
        var name = new NpgsqlConnectionStringBuilder(ConnectionString).Database;
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres" }.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string?> StartAsync()
    {
        var ct = CancellationToken.None;
        var id = await DockerTestEngine.RunAsync(
            ["run", "-d", "--rm", "-e", "POSTGRES_PASSWORD=" + Password, "-p", "127.0.0.1::5432", Image], ct, TimeSpan.FromMinutes(5));
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove(id);
        // "127.0.0.1:32768"
        var port = (await DockerTestEngine.RunAsync(["port", id, "5432/tcp"], ct)).Split('\n')[0].Split(':')[^1];
        var connectionString = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = int.Parse(port, System.Globalization.CultureInfo.InvariantCulture),
            Username = "postgres",
            Password = Password,
            Database = "postgres",
            Pooling = false,
        }.ConnectionString;
        // The image's init server listens on the socket only, so a TCP connection means the final server is up.
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(ct);
                return new NpgsqlConnectionStringBuilder(connectionString) { Pooling = true }.ConnectionString;
            }
            catch (Exception) when (deadline.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(250, ct);
            }
        }
    }

    private static void Remove(string id)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("docker", ["rm", "-f", id]) { RedirectStandardOutput = true, RedirectStandardError = true });
            process?.WaitForExit(10_000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Docker went away; --rm removes the container when it stops.
        }
    }
}
