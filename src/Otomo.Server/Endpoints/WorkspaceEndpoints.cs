using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Server.Sandboxes;

namespace Otomo.Server.Endpoints;

/// <summary>The next cron occurrence of a job (spec 17 §5.1 <c>jobs.nextRuns</c>).</summary>
public sealed record JobNextRunDto(Guid JobId, string JobName, Guid AgentId, Guid TriggerId, DateTimeOffset NextFireAt);

public sealed record WorkspaceJobsDto(IReadOnlyList<JobNextRunDto> NextRuns);

/// <summary>Everything the overview page shows, in one call; events keep it live afterwards (spec 17 §5.1).</summary>
public sealed record WorkspaceStatusDto(
    IReadOnlyList<AgentSummaryDto> Agents,
    IReadOnlyList<RunDto> RunningRuns,
    int PendingInputCount,
    WorkspaceJobsDto Jobs,
    SandboxEngineDto SandboxEngine);

/// <summary>Workspace status for the overview (spec 17 OR-01).</summary>
internal static class WorkspaceEndpoints
{
    /// <summary>How many upcoming job runs the status lists.</summary>
    public const int NextRunCount = 10;

    /// <summary>How many active runs the status lists, newest first.</summary>
    public const int RunningRunCount = 100;

    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workspace/status", StatusAsync).WithTags("Workspace").WithName("Workspace_Status");
    }

    private static async Task<Ok<WorkspaceStatusDto>> StatusAsync(OtomoDbContext db, SandboxEngine engine, CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking().Where(a => a.ArchivedAt == null).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);
        var ids = agents.Select(a => a.Id).ToArray();
        var states = await db.AgentRuntimeStates.AsNoTracking().Where(s => ids.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, ct);
        var sandboxes = await db.Sandboxes.AsNoTracking().Where(s => ids.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, s => s.Status, ct);
        var summaries = agents.Select(a => AgentEndpoints.ToSummary(a, states.GetValueOrDefault(a.Id), sandboxes.TryGetValue(a.Id, out var s) ? s : null)).ToList();

        var running = await db.Runs.AsNoTracking()
            .Where(r => r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(RunningRunCount).ToListAsync(ct);
        var pending = await db.InputRequests.AsNoTracking().CountAsync(r => r.Status == InputRequestStatus.Pending, ct);

        // Triggers have no workspace filter of their own: they are reached through the filtered jobs (D29).
        var next = await (
            from j in db.Jobs.AsNoTracking()
            where j.Enabled && j.ArchivedAt == null
            join t in db.JobTriggers.AsNoTracking() on j.Id equals t.JobId
            where t.Enabled && t.Kind == JobTriggerKind.Cron && t.NextFireAt != null
            select new { j.Id, j.Name, j.AgentId, TriggerId = t.Id, t.NextFireAt }).ToListAsync(ct);
        var nextRuns = next.OrderBy(n => n.NextFireAt).Take(NextRunCount)
            .Select(n => new JobNextRunDto(n.Id, n.Name, n.AgentId, n.TriggerId, n.NextFireAt!.Value)).ToList();

        var status = engine.Current;
        return TypedResults.Ok(new WorkspaceStatusDto(
            summaries,
            [.. running.Select(r => RunEndpoints.ToDto(r, null, null))],
            pending,
            new WorkspaceJobsDto(nextRuns),
            new SandboxEngineDto(status.Provider, status.Status, status.Version, status.Endpoint, status.Error)));
    }
}
