using Microsoft.EntityFrameworkCore;

namespace Otomo.Persistence.Startup;

/// <summary>
/// Seeds built-in rows after migrations (spec 02 §6). Must be idempotent: built-ins are matched by
/// <c>WellKnownIds</c> and updated in place when their content changes.
/// </summary>
public interface ISeedContributor
{
    /// <summary>Lower runs first. The default workspace uses 0.</summary>
    int Order { get; }

    Task SeedAsync(OtomoDbContext db, CancellationToken ct);
}

public static class SeedHelpers
{
    /// <summary>
    /// Inserts <paramref name="desired"/> or copies its content onto the existing row with the same ID.
    /// Only saves when something changed.
    /// </summary>
    public static async Task UpsertBuiltInAsync<T>(OtomoDbContext db, T desired, Action<T, T> copyContent, CancellationToken ct)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(copyContent);
        var key = db.Entry(desired).Property("Id").CurrentValue;
        var existing = await db.Set<T>().IgnoreQueryFilters().FirstOrDefaultAsync(e => EF.Property<Guid>(e, "Id") == (Guid)key!, ct);
        if (existing is null)
        {
            db.Set<T>().Add(desired);
        }
        else
        {
            copyContent(desired, existing);
        }
    }
}

/// <summary>Creates the default workspace (D1).</summary>
public sealed class DefaultWorkspaceSeed : ISeedContributor
{
    public int Order => 0;

    public async Task SeedAsync(OtomoDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!await db.Workspaces.AnyAsync(w => w.Id == Core.WellKnownIds.DefaultWorkspace, ct))
        {
            db.Workspaces.Add(new Core.Entities.Workspace
            {
                Id = Core.WellKnownIds.DefaultWorkspace,
                Name = "My workspace",
                Slug = "default",
            });
        }
    }
}
