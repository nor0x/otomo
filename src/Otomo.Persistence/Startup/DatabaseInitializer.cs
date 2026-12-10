using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Otomo.Persistence.Startup;

/// <summary>
/// Runs at startup before anything else touches the database (spec 02 §6, DM-08): backs up a SQLite
/// database that has pending migrations, migrates, then seeds.
/// </summary>
public sealed class DatabaseInitializer(
    IServiceScopeFactory scopes,
    IOptions<DatabaseOptions> options,
    OtomoDataPaths paths,
    TimeProvider time,
    ILogger<DatabaseInitializer> logger)
{
    /// <summary>True once migrations ran and seeding finished.</summary>
    public bool IsReady { get; private set; }

    public async Task InitializeAsync(CancellationToken ct)
    {
        paths.EnsureCreated();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();

        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count > 0)
        {
            if (options.Value.Provider == DatabaseProvider.Sqlite)
            {
                await BackupSqliteAsync(db, ct);
            }
            logger.LogInformation("Applying {Count} database migrations: {Migrations}", pending.Count, string.Join(", ", pending));
            try
            {
                await db.Database.MigrateAsync(ct);
            }
            catch (Exception ex)
            {
                logger.LogCritical(ex, "Database migration failed. The server cannot start until this is fixed.");
                throw;
            }
        }

        var seeds = scope.ServiceProvider.GetServices<ISeedContributor>().OrderBy(s => s.Order);
        foreach (var seed in seeds)
        {
            await seed.SeedAsync(db, ct);
            await db.SaveChangesAsync(ct);
        }
        IsReady = true;
    }

    private async Task BackupSqliteAsync(OtomoDbContext db, CancellationToken ct)
    {
        var applied = await db.Database.GetAppliedMigrationsAsync(ct);
        if (!applied.Any())
        {
            return; // A new database has nothing to back up.
        }
        OtomoDataPaths.CreatePrivate(paths.Backups);
        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var target = Path.Combine(paths.Backups, $"otomo-{stamp}-pre-migration.db");
        // VACUUM INTO writes a consistent copy, including pages still in the WAL file.
        await db.Database.ExecuteSqlAsync($"VACUUM INTO {target}", ct);
        logger.LogInformation("Backed up the database to {BackupPath} before migrating", target);
    }
}
