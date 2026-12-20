using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Server.Api;
using Otomo.Server.Auth;
using Otomo.Server.Sandboxes;
using Otomo.Server.Workspaces;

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

/// <summary>The workspace's name and settings (spec 20 §4.2); <c>serverTimeZone</c> is what an empty time zone means.</summary>
public sealed record WorkspaceDto(Guid Id, string Name, string Slug, WorkspaceSettings Settings, string ServerTimeZone);

public sealed record WorkspaceRequest(
    [property: System.ComponentModel.DataAnnotations.Required, System.ComponentModel.DataAnnotations.StringLength(WorkspaceSettingsService.MaxNameLength, MinimumLength = 1)] string Name,
    [property: System.ComponentModel.DataAnnotations.Required] WorkspaceSettings Settings);

/// <summary>Workspace settings (spec 20 ST-01) and status for the overview (spec 17 OR-01).</summary>
internal static class WorkspaceEndpoints
{
    /// <summary>How many upcoming job runs the status lists.</summary>
    public const int NextRunCount = 10;

    /// <summary>How many active runs the status lists, newest first.</summary>
    public const int RunningRunCount = 100;

    public static void MapWorkspaceEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workspace/status", StatusAsync).WithTags("Workspace").WithName("Workspace_Status");
        app.MapGet("/api/workspace", GetAsync).WithTags("Workspace").WithName("Workspace_Get");
        app.MapPut("/api/workspace", UpdateAsync).WithValidation().WithTags("Workspace").WithName("Workspace_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        app.MapGet("/api/workspace/export", ExportAsync).WithTags("Workspace").WithName("Workspace_Export")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip");
        app.MapPost("/api/workspace/import", ImportAsync).WithTags("Workspace").WithName("Workspace_Import")
            .DisableAntiforgery().Accepts<IFormFile>("multipart/form-data")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
    }

    /// <summary>The workspace configuration package (spec 20 §6.5); never secret values or webhook tokens.</summary>
    private static async Task<FileContentHttpResult> ExportAsync(ClaimsPrincipal user, WorkspacePackageService packages, TimeProvider time, CancellationToken ct)
    {
        var package = await packages.ExportAsync(UserId(user), ct);
        return TypedResults.File(package.ToZip(), "application/zip", $"otomo-workspace-{time.GetUtcNow():yyyyMMdd}.zip");
    }

    /// <summary>Imports a package uploaded as the multipart field <c>package</c>; <c>dryRun</c> only reports, <c>overwrite</c> updates existing items.</summary>
    private static async Task<Ok<WorkspaceImportResultDto>> ImportAsync(
        HttpRequest request, ClaimsPrincipal user, WorkspacePackageService packages, CancellationToken ct, bool dryRun = false, bool overwrite = false)
    {
        if (request.ContentLength > WorkspacePackage.MaxPackageBytes + (64 * 1024))
        {
            throw PackageTooLarge();
        }
        if (!request.HasFormContentType)
        {
            throw new OtomoException("unsupported_media_type", "Upload the package as multipart/form-data.", 415);
        }
        var form = await request.ReadFormAsync(ct);
        var file = form.Files.GetFile("package") ?? throw OtomoException.Validation("package_missing", "The form needs a 'package' field.");
        if (file.Length > WorkspacePackage.MaxPackageBytes)
        {
            throw PackageTooLarge();
        }
        await using var stream = file.OpenReadStream();
        var package = await WorkspacePackage.ReadZipAsync(stream, ct);
        return TypedResults.Ok(await packages.ImportAsync(package, UserId(user), dryRun, overwrite, ct));

        static OtomoException PackageTooLarge() => new("payload_too_large", "Workspace packages can be at most 100 MB.", 413);
    }

    private static Guid UserId(ClaimsPrincipal user) =>
        user.GetUserId() ?? throw OtomoException.Forbidden("unauthorized", "Sign in to export or import the workspace.");

    private static WorkspaceDto ToDto(Core.Entities.Workspace w, TimeProvider time) =>
        new(w.Id, w.Name, w.Slug, w.Settings, time.LocalTimeZone.Id);

    private static async Task<Ok<WorkspaceDto>> GetAsync(HttpResponse response, WorkspaceSettingsService service, TimeProvider time, CancellationToken ct)
    {
        var workspace = await service.GetAsync(ct);
        ETags.Set(response, workspace.ConcurrencyStamp);
        return TypedResults.Ok(ToDto(workspace, time));
    }

    private static async Task<Ok<WorkspaceDto>> UpdateAsync(
        WorkspaceRequest request, HttpRequest http, HttpResponse response, WorkspaceSettingsService service, TimeProvider time, CancellationToken ct)
    {
        var current = await service.GetAsync(ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var saved = await service.UpdateAsync(new WorkspaceUpdate(request.Name, request.Settings), stamp, ct);
        ETags.Set(response, saved.ConcurrencyStamp);
        return TypedResults.Ok(ToDto(saved, time));
    }

    private static async Task<Ok<WorkspaceStatusDto>> StatusAsync(OtomoDbContext db, SandboxEngine engine, CancellationToken ct)
    {
        var agents = await db.Agents.AsNoTracking().Where(a => a.ArchivedAt == null).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);
        var ids = agents.Select(a => a.Id).ToArray();
        var states = await db.AgentRuntimeStates.AsNoTracking().Where(s => ids.Contains(s.AgentId)).ToDictionaryAsync(s => s.AgentId, ct);
        var sandboxes = await db.Sandboxes.AsNoTracking().Where(s => s.AgentId != null && ids.Contains(s.AgentId.Value)).ToDictionaryAsync(s => s.AgentId!.Value, s => s.Status, ct);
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
