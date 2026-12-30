using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;
using Otomo.Server.Jobs;

namespace Otomo.Server.Workspaces;

/// <summary>What <c>PUT /api/workspace</c> saves (spec 20 §4.2).</summary>
public sealed record WorkspaceUpdate(string Name, WorkspaceSettings Settings);

/// <summary>
/// The current workspace's name and settings (spec 20 ST-01): validation, saving with the ETag, and keeping cron schedules
/// in step with the workspace time zone (spec 16 §9.1: triggers without their own zone use it).
/// </summary>
public sealed class WorkspaceSettingsService(OtomoDbContext db, IJobScheduler scheduler)
{
    public const int MaxNameLength = 100;
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 3650;

    public async Task<Workspace> GetAsync(CancellationToken ct, bool tracking = false)
    {
        var query = tracking ? db.Workspaces : db.Workspaces.AsNoTracking();
        return await query.FirstOrDefaultAsync(w => w.Id == db.CurrentWorkspaceId, ct)
            ?? throw OtomoException.NotFound("workspace_not_found", "The workspace does not exist.");
    }

    /// <summary>Saves name and settings; <paramref name="ifMatch"/> is the stamp the client saw. Re-syncs cron triggers when the zone changed.</summary>
    public async Task<Workspace> UpdateAsync(WorkspaceUpdate update, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var workspace = await GetAsync(ct, tracking: true);
        db.Entry(workspace).Property(w => w.ConcurrencyStamp).OriginalValue = ifMatch;
        var settings = await ValidateAsync(update, ct);
        var zoneChanged = !string.Equals(Normalize(workspace.Settings.TimeZone), settings.TimeZone, StringComparison.Ordinal);
        workspace.Name = update.Name.Trim();
        // The backup page owns the schedule, Settings → Speech the speech settings (spec 29 §4.1).
        workspace.Settings = settings with { Backup = workspace.Settings.Backup, Speech = workspace.Settings.Speech };
        db.Entry(workspace).State = EntityState.Modified; // always a new ETag
        await db.SaveChangesAsync(ct);
        if (zoneChanged)
        {
            await scheduler.SyncWorkspaceZoneAsync(ct);
        }
        return workspace;
    }

    /// <summary>Settings with a valid zone, model references and template, or <c>400</c> with the field's error code.</summary>
    public async Task<WorkspaceSettings> ValidateAsync(WorkspaceUpdate update, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(update);
        var name = (update.Name ?? "").Trim();
        if (name.Length is 0 or > MaxNameLength)
        {
            throw OtomoException.Validation("invalid_name", $"The workspace needs a name of at most {MaxNameLength} characters.");
        }
        var s = update.Settings ?? new WorkspaceSettings();
        var zone = Normalize(s.TimeZone);
        if (zone is not null && CronSchedule.FindZone(zone) is null)
        {
            throw OtomoException.Validation("invalid_time_zone", $"The time zone '{zone}' is not known. Use an IANA name such as Europe/Berlin.");
        }
        if (!Otomo.Server.CliAccounts.CliUpdatePlanner.IsValid(s.CliUpdates ?? new CliUpdateWindow()))
        {
            throw OtomoException.Validation("invalid_cli_update_window", "The CLI update window needs a start such as 03:00 and 1 to 24 hours.");
        }
        if (s.RetentionDays is < MinRetentionDays or > MaxRetentionDays)
        {
            throw OtomoException.Validation("invalid_retention", $"Log retention is between {MinRetentionDays} and {MaxRetentionDays} days.");
        }
        await RequireModelAsync(s.DefaultModel, "invalid_default_model", embedding: false, ct);
        await RequireModelAsync(s.SmallTaskModel, "invalid_small_task_model", embedding: false, ct);
        await RequireModelAsync(s.DefaultEmbeddingModel, "invalid_default_embedding_model", embedding: true, ct);
        if (s.DefaultSandboxTemplateId is { } templateId && !await db.SandboxTemplates.AsNoTracking().AnyAsync(t => t.Id == templateId, ct))
        {
            throw OtomoException.Validation("invalid_default_sandbox_template", "The default sandbox template does not exist.");
        }
        return s with { TimeZone = zone, CliUpdates = s.CliUpdates ?? new CliUpdateWindow() };
    }

    private async Task RequireModelAsync(ModelRef? model, string errorCode, bool embedding, CancellationToken ct)
    {
        if (model is null)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(model.ModelId) || !await db.ProviderConnections.AsNoTracking().AnyAsync(c => c.Id == model.ConnectionId, ct))
        {
            throw OtomoException.Validation(errorCode, "The model's provider connection does not exist.");
        }
        // A model the catalog knows must be of the right kind; unknown models are allowed (catalogs can be incomplete).
        var info = await db.ModelInfos.AsNoTracking().FirstOrDefaultAsync(m => m.ConnectionId == model.ConnectionId && m.ModelId == model.ModelId, ct);
        if (info is not null && info.IsEmbedding != embedding)
        {
            throw OtomoException.Validation(errorCode, embedding ? "The model is not an embedding model." : "An embedding model cannot be the default chat model.");
        }
    }

    private static string? Normalize(string? zone) => string.IsNullOrWhiteSpace(zone) ? null : zone.Trim();
}
