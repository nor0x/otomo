using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Otomo.Core;

namespace Otomo.Persistence.Interceptors;

/// <summary>
/// Stamps <c>WorkspaceId</c>, timestamps, <c>CreatedByUserId</c> and <c>ConcurrencyStamp</c> on save (spec 02 §4.1, DM-05).
/// </summary>
public sealed class AuditSaveChangesInterceptor(TimeProvider time) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        Stamp(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        Stamp(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Stamp(DbContext? context)
    {
        if (context is not OtomoDbContext db)
        {
            return;
        }
        var now = time.GetUtcNow();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    if (entry.Entity is ICreatedAt created && created.CreatedAt == default)
                    {
                        created.CreatedAt = now;
                    }
                    if (entry.Entity is WorkspaceEntity added)
                    {
                        if (added.WorkspaceId == Guid.Empty)
                        {
                            added.WorkspaceId = db.Workspace.WorkspaceId;
                        }
                        added.CreatedByUserId ??= db.Workspace.UserId;
                        added.UpdatedAt = now;
                    }
                    break;

                case EntityState.Modified:
                    if (entry.Entity is WorkspaceEntity modified)
                    {
                        modified.UpdatedAt = now;
                    }
                    if (entry.Entity is IConcurrencyStamped)
                    {
                        var stamp = entry.Property(nameof(IConcurrencyStamped.ConcurrencyStamp));
                        stamp.CurrentValue = (int)stamp.OriginalValue! + 1;
                    }
                    break;
            }
        }
    }
}
