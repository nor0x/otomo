using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Otomo.Core.Abstractions;

namespace Otomo.Persistence;

/// <summary>
/// Used by <c>dotnet ef</c> (see <c>scripts/ef.sh</c>): <c>-- --provider Sqlite|Postgres</c> picks the provider
/// and with it the migrations assembly.
/// </summary>
public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<OtomoDbContext>
{
    public OtomoDbContext CreateDbContext(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var provider = DatabaseProvider.Sqlite;
        // The first --provider wins, so `dotnet ef ... -- --provider X` overrides a project's default.
        var index = Array.IndexOf(args, "--provider");
        if (index >= 0 && index + 1 < args.Length)
        {
            provider = Enum.Parse<DatabaseProvider>(args[index + 1], ignoreCase: true);
        }
        var options = new DatabaseOptions
        {
            Provider = provider,
            ConnectionString = provider == DatabaseProvider.Postgres
                ? "Host=localhost;Database=otomo_design;Username=otomo;Password=design"
                : "Data Source=otomo-design.db",
        };
        var builder = new DbContextOptionsBuilder<OtomoDbContext>();
        OtomoDbOptions.Configure(builder, options, paths: null);
        return new OtomoDbContext(builder.Options, FixedWorkspaceContext.System);
    }
}
