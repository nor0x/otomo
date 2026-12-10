using Microsoft.EntityFrameworkCore.Design;

namespace Otomo.Persistence.Postgres;

/// <summary>Lets `dotnet ef` find <see cref="OtomoDbContext"/> in this migrations project (Postgres provider).</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<OtomoDbContext>
{
    public OtomoDbContext CreateDbContext(string[] args) =>
        new DesignTimeDbContextFactory().CreateDbContext([.. args, "--provider", "Postgres"]);
}
