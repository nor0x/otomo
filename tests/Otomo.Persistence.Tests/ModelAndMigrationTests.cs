using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Shouldly;

namespace Otomo.Persistence.Tests;

public sealed class ModelAndMigrationTests
{
    [Theory]
    [MemberData(nameof(TestDatabase.Providers), MemberType = typeof(TestDatabase))]
    public async Task Migrations_apply_to_an_empty_database_with_no_pending_model_changes(DatabaseProvider provider)
    {
        await using var database = await TestDatabase.CreateAsync(provider, migrate: true);
        await using var db = database.CreateContext();

        (await db.Database.GetPendingMigrationsAsync(TestContext.Current.CancellationToken)).ShouldBeEmpty();
        db.Database.HasPendingModelChanges().ShouldBeFalse();
    }

    [Theory]
    [InlineData(DatabaseProvider.Sqlite)]
    [InlineData(DatabaseProvider.Postgres)]
    public void Model_builds_for_each_provider_without_a_server(DatabaseProvider provider)
    {
        var builder = new DbContextOptionsBuilder<OtomoDbContext>();
        OtomoDbOptions.Configure(builder, new DatabaseOptions
        {
            Provider = provider,
            ConnectionString = provider == DatabaseProvider.Sqlite ? "Data Source=:memory:" : "Host=localhost",
        }, paths: null);
        using var db = new OtomoDbContext(builder.Options, Core.Abstractions.FixedWorkspaceContext.System);

        var tables = db.Model.GetEntityTypes().Select(e => e.GetTableName()).ToList();
        tables.ShouldContain("agents");
        tables.ShouldContain("agent_versions");
        tables.ShouldContain("users");
        tables.ShouldAllBe(t => !t!.Any(char.IsUpper));

        var migrations = db.GetService<IMigrationsAssembly>().Migrations;
        migrations.ShouldNotBeEmpty();
    }

    [Fact]
    public void Json_columns_are_jsonb_on_postgres_and_enums_are_strings()
    {
        var builder = new DbContextOptionsBuilder<OtomoDbContext>();
        OtomoDbOptions.Configure(builder, new DatabaseOptions { Provider = DatabaseProvider.Postgres, ConnectionString = "Host=localhost" }, null);
        using var db = new OtomoDbContext(builder.Options, Core.Abstractions.FixedWorkspaceContext.System);

        var agentVersion = db.Model.FindEntityType(typeof(Core.Entities.AgentVersion))!;
        agentVersion.FindProperty(nameof(Core.Entities.AgentVersion.Config))!.GetColumnType().ShouldBe("jsonb");

        var run = db.Model.FindEntityType(typeof(Core.Entities.Run))!;
        var status = run.FindProperty(nameof(Core.Entities.Run.Status))!;
        status.GetValueConverter()!.ProviderClrType.ShouldBe(typeof(string));
        status.GetMaxLength().ShouldBe(32);
    }
}
