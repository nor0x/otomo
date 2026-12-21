using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Sandbox;

namespace Otomo.Server.Sandboxes;

using Sandbox = Otomo.Core.Entities.Sandbox;

/// <summary>
/// Reconciliation (spec 09 §6.5: at startup and every 5 minutes) and the reaper (§6.6: every minute): idle suspend,
/// auto rebuild on idle and template image pruning. The reaper may read across workspaces (AGENTS.md) so that it never
/// mistakes another workspace's container for an orphan.
/// </summary>
public sealed partial class SandboxReaper(
    ISandboxProvider provider,
    SandboxManager manager,
    IServiceScopeFactory scopes,
    IOptions<SandboxOptions> options,
    IOptions<Otomo.Server.CliAccounts.CliAccountOptions> accountOptions,
    TimeProvider time,
    ILogger<SandboxReaper> log)
{
    public static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ImageRetention = TimeSpan.FromDays(7);

    /// <summary>When each template image was first seen unused (in memory: a restart starts the 7 days again).</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _unusedSince = new(StringComparer.Ordinal);

    /// <summary>Brings rows in line with the engine and removes containers that belong to no sandbox (§6.5).</summary>
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var containers = await provider.ListManagedAsync(ct);
        List<Sandbox> rows;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            rows = await db.Sandboxes.IgnoreQueryFilters().AsNoTracking().ToListAsync(ct);
        }
        var known = rows.Select(r => r.Id).ToHashSet();
        var bySandbox = containers.Where(c => c.SandboxId is not null).GroupBy(c => c.SandboxId!.Value).ToDictionary(g => g.Key, g => g.First());

        foreach (var row in rows)
        {
            if (row.Status == SandboxStatus.None)
            {
                continue;
            }
            try
            {
                bySandbox.TryGetValue(row.Id, out var container);
                if (container is null)
                {
                    // Gone (removed by hand, engine reset). The volume may be gone too; the next use provisions again.
                    if (row.Status is not SandboxStatus.Stopped and not SandboxStatus.Failed)
                    {
                        LogMissing(row.Id, row.Status);
                    }
                    await manager.ObserveAsync(row.Id, row.Status == SandboxStatus.Failed ? SandboxStatus.Failed : SandboxStatus.Stopped, ct);
                }
                else if (container.IsRunning)
                {
                    // Health check, and after a server restart: reopen the session and the bridge.
                    await manager.EnsureRunningAsync(row.Id, recreate: false, touch: false, ct);
                }
                else if (row.Status is SandboxStatus.Running or SandboxStatus.Provisioning or SandboxStatus.Deleting)
                {
                    await manager.ObserveAsync(row.Id, SandboxStatus.Suspended, ct);
                }
                else
                {
                    await manager.ForgetAsync(row.Id);
                }
            }
            catch (OtomoException ex)
            {
                LogReconcileFailed(ex, row.Id);
            }
        }

        foreach (var orphan in containers.Where(c => c.SandboxId is { } id && !known.Contains(id)))
        {
            LogOrphan(orphan.ContainerId, orphan.SandboxId!.Value);
            await provider.RemoveContainerAsync(new Sandbox { Id = orphan.SandboxId.Value, WorkspaceId = orphan.WorkspaceId ?? Guid.Empty }, ct);
        }
    }

    /// <summary>Idle suspend and auto rebuild (§6.6), then image pruning.</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        List<IdleCandidate> candidates;
        HashSet<Guid> busyAgents;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var running = await (
                from s in db.Sandboxes
                where s.Status == SandboxStatus.Running
                join a in db.Agents on s.AgentId equals (Guid?)a.Id
                join t in db.SandboxTemplates on s.TemplateId equals t.Id into templates
                from t in templates.DefaultIfEmpty()
                select new { s.Id, s.AgentId, s.LastActiveAt, a.CurrentVersionId, s.TemplateRevision, Current = t == null ? null : t.Revision })
                .ToListAsync(ct);
            var versionIds = running.Select(r => r.CurrentVersionId).Distinct().ToArray();
            var idleMinutes = (await db.AgentVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id)).Select(v => new { v.Id, v.Config }).ToListAsync(ct))
                .ToDictionary(v => v.Id, v => v.Config.Sandbox.IdleSuspendMinutes);
            candidates = [.. running.Select(r => new IdleCandidate(r.Id, r.AgentId!.Value, r.LastActiveAt, idleMinutes.GetValueOrDefault(r.CurrentVersionId, 30),
                r.TemplateRevision, r.Current))];
            var agentIds = candidates.Select(c => c.AgentId).Distinct().ToArray();
            busyAgents = [.. await db.Runs.Where(r => agentIds.Contains(r.AgentId) && (r.Status == RunStatus.Running || r.Status == RunStatus.Queued))
                .Select(r => r.AgentId).Distinct().ToListAsync(ct)];
        }

        foreach (var c in candidates)
        {
            var idleFor = now - (c.LastActiveAt ?? DateTimeOffset.MinValue);
            if (idleFor < TimeSpan.FromMinutes(Math.Max(1, c.IdleSuspendMinutes)) || busyAgents.Contains(c.AgentId) || manager.IsAttached(c.SandboxId))
            {
                continue;
            }
            var rebuild = options.Value.AutoRebuild && c.TemplateRevision is { } current && current != c.SandboxRevision;
            try
            {
                await manager.StopAsync(c.SandboxId, SandboxStatus.Suspended, removeContainer: rebuild, ct);
                LogSuspended(c.SandboxId, (int)idleFor.TotalMinutes, rebuild);
            }
            catch (OtomoException ex)
            {
                LogReconcileFailed(ex, c.SandboxId);
            }
        }

        await StopIdleAccountSandboxesAsync(now, ct);
        await PruneImagesAsync(now, ct);
    }

    /// <summary>Account sandboxes stop after a few idle minutes (spec 28 §6.6); nothing runs in them between checks.</summary>
    private async Task StopIdleAccountSandboxesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var limit = now - TimeSpan.FromMinutes(Math.Max(1, accountOptions.Value.IdleStopMinutes));
        List<Guid> idle;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            idle = await db.Sandboxes.IgnoreQueryFilters()
                .Where(s => s.Purpose == SandboxPurpose.CliAccount && s.Status == SandboxStatus.Running && (s.LastActiveAt == null || s.LastActiveAt < limit))
                .Select(s => s.Id).ToListAsync(ct);
        }
        foreach (var id in idle.Where(id => !manager.IsAttached(id)))
        {
            try
            {
                await manager.StopAsync(id, SandboxStatus.Suspended, ct);
            }
            catch (OtomoException ex)
            {
                LogReconcileFailed(ex, id);
            }
        }
    }

    private sealed record IdleCandidate(Guid SandboxId, Guid AgentId, DateTimeOffset? LastActiveAt, int IdleSuspendMinutes, string SandboxRevision, string? TemplateRevision);

    /// <summary>Removes template images no sandbox, container or current template revision has used for 7 days.</summary>
    private async Task PruneImagesAsync(DateTimeOffset now, CancellationToken ct)
    {
        var images = await provider.ListTemplateImagesAsync(ct);
        if (images.Count == 0)
        {
            _unusedSince.Clear();
            return;
        }
        var containers = await provider.ListManagedAsync(ct);
        HashSet<string> used;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OtomoDbContext>();
            var sandboxTags = await db.Sandboxes.IgnoreQueryFilters().Where(s => s.ImageTag != null).Select(s => s.ImageTag!).ToListAsync(ct);
            var templates = await db.SandboxTemplates.IgnoreQueryFilters().Where(t => t.DockerfileFragment != null)
                .Select(t => new { t.Id, t.Revision }).ToListAsync(ct);
            used = [.. sandboxTags, .. containers.Where(c => c.ImageTag is not null).Select(c => c.ImageTag!),
                .. templates.Select(t => SandboxNames.TemplateImage(t.Id, t.Revision))];
        }
        foreach (var image in images)
        {
            if (used.Contains(image.ImageTag))
            {
                _unusedSince.TryRemove(image.ImageTag, out _);
                continue;
            }
            var since = _unusedSince.GetOrAdd(image.ImageTag, now);
            if (now - since >= ImageRetention)
            {
                await provider.RemoveImageAsync(image.ImageTag, ct);
                _unusedSince.TryRemove(image.ImageTag, out _);
                LogPruned(image.ImageTag);
            }
        }
        foreach (var gone in _unusedSince.Keys.Except(images.Select(i => i.ImageTag)).ToList())
        {
            _unusedSince.TryRemove(gone, out _);
        }
    }


    [LoggerMessage(Level = LogLevel.Warning, Message = "Reconciling sandbox {SandboxId} failed")]
    private partial void LogReconcileFailed(Exception ex, Guid sandboxId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sandbox {SandboxId} was {Status} but its container is gone")]
    private partial void LogMissing(Guid sandboxId, SandboxStatus status);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Removing container {ContainerId}: sandbox {SandboxId} does not exist (the volume is kept)")]
    private partial void LogOrphan(string containerId, Guid sandboxId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Suspended sandbox {SandboxId} after {IdleMinutes} idle minutes (container replaced for the new template revision: {Rebuild})")]
    private partial void LogSuspended(Guid sandboxId, int idleMinutes, bool rebuild);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed unused template image {ImageTag}")]
    private partial void LogPruned(string imageTag);
}

/// <summary>
/// Runs <see cref="SandboxReaper"/>: reconciliation at startup and every 5 minutes, the sweep every minute, while the
/// engine is available. A class of its own so tests can drive the passes without the timer.
/// </summary>
public sealed partial class SandboxReaperService(SandboxReaper reaper, SandboxEngine engine, TimeProvider time, ILogger<SandboxReaperService> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastReconcile = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(SandboxReaper.SweepInterval, time);
        do
        {
            try
            {
                if (engine.IsAvailable)
                {
                    if (time.GetUtcNow() - lastReconcile >= SandboxReaper.ReconcileInterval)
                    {
                        await reaper.ReconcileAsync(stoppingToken);
                        lastReconcile = time.GetUtcNow();
                    }
                    await reaper.SweepAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                LogPassFailed(ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Sandbox reaper pass failed")]
    private partial void LogPassFailed(Exception ex);
}
