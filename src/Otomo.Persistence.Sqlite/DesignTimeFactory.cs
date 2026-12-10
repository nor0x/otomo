using Microsoft.EntityFrameworkCore.Design;

namespace Otomo.Persistence.Sqlite;

/// <summary>Lets `dotnet ef` find <see cref="OtomoDbContext"/> in this migrations project (Sqlite provider).</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<OtomoDbContext>
{
    public OtomoDbContext CreateDbContext(string[] args) =>
        new DesignTimeDbContextFactory().CreateDbContext([.. args, "--provider", "Sqlite"]);
}
