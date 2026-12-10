using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;

namespace Otomo.Server.Auth;

/// <summary>Whether the owner exists yet (spec 03 §5.5). Cached once true.</summary>
public sealed class SetupState
{
    private volatile bool _isSetUp;

    /// <summary>Serializes setup so two concurrent requests cannot both create an owner.</summary>
    public SemaphoreSlim Lock { get; } = new(1, 1);

    /// <summary>Generated at startup when no setup token is configured and the server binds beyond loopback.</summary>
    public string? GeneratedSetupToken { get; set; }

    public async Task<bool> NeedsSetupAsync(OtomoDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (_isSetUp)
        {
            return false;
        }
        _isSetUp = await db.Users.AnyAsync(ct);
        return !_isSetUp;
    }

    public void MarkSetUp() => _isSetUp = true;

    /// <summary>The owner of the default workspace, or null before setup.</summary>
    public static async Task<Guid?> FindOwnerIdAsync(OtomoDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.WorkspaceMembers
            .Where(m => m.WorkspaceId == WellKnownIds.DefaultWorkspace && m.Role == WorkspaceRole.Owner)
            .OrderBy(m => m.CreatedAt)
            .Select(m => (Guid?)m.UserId)
            .FirstOrDefaultAsync(ct);
    }
}
