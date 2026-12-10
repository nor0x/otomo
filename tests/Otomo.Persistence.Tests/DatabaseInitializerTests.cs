using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence.Startup;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class DatabaseInitializerTests : IDisposable
{
    private readonly string _dataDir = Directory.CreateTempSubdirectory("otomo-data-").FullName;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dataDir, recursive: true);
    }

    private ServiceProvider BuildServices(TestSeed? seed = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection().AddLogging(l => l.SetMinimumLevel(LogLevel.Warning));
        services.AddOtomoPersistence(configuration, new OtomoDataPaths(_dataDir));
        if (seed is not null)
        {
            services.AddScoped<ISeedContributor>(_ => seed);
        }
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Fresh_start_creates_the_database_and_seed_rows_and_a_second_start_changes_nothing()
    {
        await using (var services = BuildServices())
        {
            await services.GetRequiredService<DatabaseInitializer>().InitializeAsync(Ct);
            services.GetRequiredService<DatabaseInitializer>().IsReady.ShouldBeTrue();
        }
        File.Exists(Path.Combine(_dataDir, "otomo.db")).ShouldBeTrue();

        await using (var services = BuildServices())
        {
            await services.GetRequiredService<DatabaseInitializer>().InitializeAsync(Ct);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var workspace = await db.Workspaces.SingleAsync(Ct);
            workspace.Id.ShouldBe(WellKnownIds.DefaultWorkspace);
            workspace.Slug.ShouldBe("default");
        }
        Directory.GetFiles(Path.Combine(_dataDir, "backups")).ShouldBeEmpty();
    }

    [Fact]
    public async Task Changed_built_in_content_is_updated_in_place()
    {
        await using (var services = BuildServices(new TestSeed("v1")))
        {
            await services.GetRequiredService<DatabaseInitializer>().InitializeAsync(Ct);
        }
        await using (var services = BuildServices(new TestSeed("v2")))
        {
            await services.GetRequiredService<DatabaseInitializer>().InitializeAsync(Ct);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var template = await db.SandboxTemplates.SingleAsync(Ct);
            template.Id.ShouldBe(TestSeed.Id);
            template.Description.ShouldBe("v2");
        }
    }

    private sealed class TestSeed(string description) : ISeedContributor
    {
        public static readonly Guid Id = new("01900000-0000-7000-8000-00000000ffff");

        public int Order => 10;

        public Task SeedAsync(OtomoDbContext db, CancellationToken ct) => SeedHelpers.UpsertBuiltInAsync(
            db,
            new SandboxTemplate { Id = Id, WorkspaceId = WellKnownIds.DefaultWorkspace, Name = "test", Description = description, BaseImage = "img", IsBuiltIn = true },
            (desired, existing) => existing.Description = desired.Description,
            ct);
    }
}
