using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Persistence;

namespace Otomo.Server.Preferences;

/// <summary>A user's preference document; <c>Stamp</c> is its ETag (0 while the user has none and sees the defaults).</summary>
public sealed record StoredPreference(string Key, JsonElement Value, int Stamp, bool IsDefault);

/// <summary>
/// Per-user preference documents (spec 20 ST-02), validated against their schemas on every write and announced with
/// <c>preferences.updated</c> so other open clients reload them. The same path serves the API and <c>update_layout</c>.
/// </summary>
public sealed class PreferenceService(OtomoDbContext db, IEventPublisher events, Home.HomePackService homePacks)
{
    public const string UpdatedEvent = "preferences.updated";

    public async Task<StoredPreference> GetAsync(Guid userId, string key, CancellationToken ct)
    {
        PreferenceSchemas.SchemaText(key); // 404 for unknown keys
        var row = await db.UserPreferences.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId && p.Key == key, ct);
        return row is null
            ? new StoredPreference(key, PreferenceSchemas.Default(key), 0, true)
            : new StoredPreference(key, PreferenceSchemas.Effective(key, row.Value), row.ConcurrencyStamp, false);
    }

    /// <summary>
    /// Validates and saves a whole document. <paramref name="ifMatch"/> is the stamp the writer saw (0 = the defaults);
    /// a different current stamp is <c>412 concurrency_conflict</c>. A layout of version 1 (an older client) is merged
    /// into the stored version 2 document, replacing only its widgets (spec 23 §4.5).
    /// </summary>
    public async Task<StoredPreference> SaveAsync(Guid userId, string key, JsonElement value, int ifMatch, CancellationToken ct)
    {
        PreferenceSchemas.RequireValid(key, value);
        var row = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId && p.Key == key, ct);
        if (key == PreferenceSchemas.Layout && LayoutUpgrader.IsV1(value))
        {
            value = LayoutUpgrader.MergeV1(PreferenceSchemas.Effective(key, row?.Value), value);
            PreferenceSchemas.RequireValid(key, value);
        }
        if (key == PreferenceSchemas.Appearance && AppTheme(value) is { } appTheme && appTheme != AppTheme(row?.Value))
        {
            // Spec 26 §6.7: only an app-wide theme that passes contrast; one chosen earlier may stay while it changes.
            await homePacks.RequireAppThemeAsync(appTheme, ct);
        }
        if ((row?.ConcurrencyStamp ?? 0) != ifMatch)
        {
            throw new OtomoException("concurrency_conflict", "The preference was changed elsewhere. Reload it and try again.", 412);
        }
        if (row is null)
        {
            // Stamp 1 for a new row, so a second writer that also saw the defaults (stamp 0) conflicts.
            row = new UserPreference { UserId = userId, Key = key, Value = value.Clone(), ConcurrencyStamp = 1 };
            db.UserPreferences.Add(row);
        }
        else
        {
            db.Entry(row).Property(p => p.ConcurrencyStamp).OriginalValue = ifMatch;
            row.Value = value.Clone();
            db.Entry(row).State = EntityState.Modified;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (ifMatch == 0)
        {
            // Two first writes at once: the unique (workspace, user, key) index lets only one in.
            throw new OtomoException("concurrency_conflict", "The preference was changed elsewhere. Reload it and try again.", 412);
        }
        await events.PublishAsync("workspace", UpdatedEvent, new { key }, ct);
        return new StoredPreference(key, PreferenceSchemas.Effective(key, row.Value), row.ConcurrencyStamp, false);
    }

    private static string? AppTheme(JsonElement? appearance) =>
        appearance is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty("appTheme", out var theme) && theme.ValueKind == JsonValueKind.String
            ? theme.GetString()
            : null;

    /// <summary>The user whose layout an agent's <c>update_layout</c> changes: the workspace owner (v1 has one user, D1).</summary>
    public async Task<Guid> OwnerIdAsync(CancellationToken ct) =>
        await db.WorkspaceMembers.AsNoTracking().Where(m => m.WorkspaceId == db.CurrentWorkspaceId && m.Role == WorkspaceRole.Owner)
            .OrderBy(m => m.CreatedAt).Select(m => (Guid?)m.UserId).FirstOrDefaultAsync(ct)
        ?? throw OtomoException.Conflict("no_owner", "The workspace has no owner yet.");
}
