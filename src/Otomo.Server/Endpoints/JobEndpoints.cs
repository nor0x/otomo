using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;
using Otomo.Server.Api;
using Otomo.Server.Hosting;
using Otomo.Server.Jobs;

namespace Otomo.Server.Endpoints;

public sealed record JobTriggerDto(
    Guid Id,
    JobTriggerKind Kind,
    string? CronExpression,
    string? TimeZone,
    bool Enabled,
    DateTimeOffset? NextFireAt,
    DateTimeOffset? LastFiredAt,
    DateTimeOffset CreatedAt,
    // Only in the answer that created or rotated a webhook trigger: the URL with its token, shown once.
    string? WebhookUrl);

/// <summary>The latest job run that is not queued (for lists).</summary>
public sealed record JobRunSummaryDto(Guid Id, JobRunStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

public sealed record JobDto(
    Guid Id,
    Guid AgentId,
    string Name,
    string Description,
    string PromptTemplate,
    JobThreadPolicy ThreadPolicy,
    Guid? FixedThreadId,
    Guid? OutputTypeId,
    JobConcurrencyPolicy ConcurrencyPolicy,
    int MaxAttempts,
    int TimeoutMinutes,
    bool Enabled,
    bool Archived,
    IReadOnlyList<JobTriggerDto> Triggers,
    // The earliest next fire time of the job's enabled cron triggers.
    DateTimeOffset? NextFireAt,
    JobRunSummaryDto? LastRun,
    // Placeholders a manual run asks for (spec 16 §7: "Run now" variables).
    IReadOnlyList<string> RunVariables,
    // Placeholders that never get a value and render empty (a warning in the editor).
    IReadOnlyList<string> UnknownPlaceholders,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record JobRequest(
    Guid AgentId,
    [property: Required, StringLength(JobManagementService.MaxNameLength)] string Name,
    [property: StringLength(JobManagementService.MaxDescriptionLength)] string? Description,
    [property: Required, StringLength(JobTemplate.MaxTemplateLength)] string PromptTemplate,
    JobThreadPolicy ThreadPolicy = JobThreadPolicy.NewThreadPerRun,
    Guid? FixedThreadId = null,
    Guid? OutputTypeId = null,
    JobConcurrencyPolicy ConcurrencyPolicy = JobConcurrencyPolicy.Skip,
    [property: Range(1, JobManagementService.MaxAttemptsLimit)] int MaxAttempts = 1,
    [property: Range(1, JobManagementService.MaxTimeoutMinutes)] int TimeoutMinutes = 60,
    bool Enabled = true);

public sealed record SetJobEnabledRequest(bool Enabled);

public sealed record JobTriggerRequest(
    JobTriggerKind Kind,
    [property: StringLength(CronSchedule.MaxExpressionLength)] string? CronExpression = null,
    [property: StringLength(64)] string? TimeZone = null,
    bool Enabled = true);

public sealed record CronPreviewRequest(
    [property: Required, StringLength(CronSchedule.MaxExpressionLength)] string CronExpression,
    [property: StringLength(64)] string? TimeZone = null);

/// <summary>The next occurrences (UTC) and the zone they were computed in.</summary>
public sealed record CronPreviewDto(IReadOnlyList<DateTimeOffset> Occurrences, string TimeZone);

/// <summary>Renders a template; for an unsaved job the draft's name and template are given.</summary>
public sealed record RenderPreviewRequest(
    JsonObject? Variables = null,
    [property: StringLength(JobTemplate.MaxTemplateLength)] string? PromptTemplate = null,
    [property: StringLength(JobManagementService.MaxNameLength)] string? JobName = null,
    // A sample webhook body for <c>{{payload}}</c>.
    JsonNode? Payload = null,
    JobTriggerKind TriggerKind = JobTriggerKind.Manual);

public sealed record RenderPreviewDto(string Text, IReadOnlyList<string> Unknown, IReadOnlyList<string> RunVariables);

/// <summary>Starts a manual run; the request ID makes it idempotent (occurrence key <c>manual:&lt;requestId&gt;</c>).</summary>
public sealed record RunJobRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string RequestId,
    JsonObject? Variables = null);

public sealed record JobRunStartedDto(Guid JobRunId, JobRunStatus Status);

public sealed record JobRunDto(
    Guid Id,
    Guid JobId,
    Guid? TriggerId,
    JobTriggerKind TriggerKind,
    string OccurrenceKey,
    JobRunStatus Status,
    int Attempt,
    Guid? AgentId,
    Guid? ThreadId,
    Guid? RunId,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    // From the first start to the end.
    long? DurationMs,
    // All attempts' runs together.
    long CostMicroUsd,
    // A cron occurrence that fired late.
    bool Missed,
    string? ErrorMessage,
    DateTimeOffset CreatedAt);

/// <summary>Jobs and triggers (spec 16 §5.1, JB-01). The ETag of a job is its concurrency stamp.</summary>
internal static class JobEndpoints
{
    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/api/jobs").WithTags("Jobs");
        jobs.MapGet("", ListAsync).WithName("Jobs_List").ProducesProblem(StatusCodes.Status400BadRequest);
        jobs.MapPost("", CreateAsync).WithValidation().WithName("Jobs_Create").ProducesProblem(StatusCodes.Status400BadRequest);
        jobs.MapPost("/preview-cron", PreviewCronAsync).WithValidation().WithName("Jobs_PreviewCron").ProducesProblem(StatusCodes.Status400BadRequest);
        jobs.MapPost("/render-preview", RenderDraftAsync).WithValidation().WithName("Jobs_RenderDraft").ProducesProblem(StatusCodes.Status400BadRequest);
        jobs.MapGet("/{id:guid}", GetAsync).WithName("Jobs_Get").ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPut("/{id:guid}", UpdateAsync).WithValidation().WithName("Jobs_Update")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed).ProducesProblem(StatusCodes.Status428PreconditionRequired);
        jobs.MapDelete("/{id:guid}", DeleteAsync).WithName("Jobs_Delete")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        jobs.MapPut("/{id:guid}/enabled", SetEnabledAsync).WithName("Jobs_SetEnabled").ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/archive", ArchiveAsync).WithName("Jobs_Archive").ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/unarchive", UnarchiveAsync).WithName("Jobs_Unarchive").ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/render-preview", RenderAsync).WithValidation().WithName("Jobs_RenderPreview")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/triggers", AddTriggerAsync).WithValidation().WithName("Jobs_AddTrigger")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPut("/{id:guid}/triggers/{triggerId:guid}", UpdateTriggerAsync).WithValidation().WithName("Jobs_UpdateTrigger")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapDelete("/{id:guid}/triggers/{triggerId:guid}", DeleteTriggerAsync).WithName("Jobs_DeleteTrigger")
            .ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/triggers/{triggerId:guid}/rotate-token", RotateTokenAsync).WithName("Jobs_RotateToken")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/run", RunAsync).WithValidation().WithName("Jobs_Run")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapGet("/{id:guid}/runs", ListRunsAsync).WithName("Jobs_ListRuns")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapGet("/{id:guid}/runs/{jobRunId:guid}", GetRunAsync).WithName("Jobs_GetRun").ProducesProblem(StatusCodes.Status404NotFound);
        jobs.MapPost("/{id:guid}/runs/{jobRunId:guid}/cancel", CancelRunAsync).WithName("Jobs_CancelRun")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
    }

    // ---------- job runs (JB-03) ----------

    /// <summary>A manual run (spec 16 §5.1): variables from the request, the job's manual trigger if it has one.</summary>
    private static async Task<Accepted<JobRunStartedDto>> RunAsync(
        Guid id, RunJobRequest request, JobManagementService jobs, IJobService service, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.FindAsync(id, ct);
        var manual = await db.JobTriggers.AsNoTracking()
            .Where(t => t.JobId == job.Id && t.Kind == JobTriggerKind.Manual && t.Enabled)
            .OrderBy(t => t.CreatedAt).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
        var input = new JobInput { Variables = JobTemplate.ReadVariables(request.Variables) }.ToJson();
        var run = await service.TriggerAsync(new JobOccurrence(job.Id, JobTriggerKind.Manual, "manual:" + request.RequestId.Trim(), input, manual), ct);
        return TypedResults.Accepted($"/api/jobs/{job.Id}/runs/{run.Id}", new JobRunStartedDto(run.Id, run.Status));
    }

    /// <summary>The job's runs, newest first.</summary>
    private static async Task<Ok<CursorPage<JobRunDto>>> ListRunsAsync(
        Guid id, JobRunStatus? status, int? limit, string? cursor, JobManagementService jobs, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.FindAsync(id, ct);
        var page = PageRequest.From(limit, cursor);
        var query = db.JobRuns.AsNoTracking().Where(r => r.JobId == job.Id);
        if (status is { } only)
        {
            query = query.Where(r => r.Status == only);
        }
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(r => r.CreatedAt < afterTime || (r.CreatedAt == afterTime && r.Id.CompareTo(after.Id) < 0));
        }
        var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(page.Limit + 1).ToListAsync(ct);
        var costs = await CostsAsync(db, [.. rows.Take(page.Limit).Select(r => r.Id)], ct);
        return TypedResults.Ok(page.ToPage(rows, r => Cursor.From(r.CreatedAt, r.Id), r => ToDto(r, job, costs)));
    }

    private static async Task<Ok<JobRunDto>> GetRunAsync(Guid id, Guid jobRunId, JobManagementService jobs, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.FindAsync(id, ct);
        var run = await db.JobRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == jobRunId && r.JobId == job.Id, ct)
            ?? throw OtomoException.NotFound(JobErrors.JobRunNotFound, "The job run does not exist.");
        return TypedResults.Ok(ToDto(run, job, await CostsAsync(db, [run.Id], ct)));
    }

    private static async Task<Accepted<JobRunDto>> CancelRunAsync(
        Guid id, Guid jobRunId, JobManagementService jobs, IJobService service, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.FindAsync(id, ct);
        var run = await service.CancelAsync(job.Id, jobRunId, ct);
        return TypedResults.Accepted($"/api/jobs/{job.Id}/runs/{run.Id}", ToDto(run, job, await CostsAsync(db, [run.Id], ct)));
    }

    private static async Task<Dictionary<Guid, long>> CostsAsync(OtomoDbContext db, List<Guid> jobRunIds, CancellationToken ct)
    {
        var rows = await db.Runs.AsNoTracking()
            .Where(r => r.JobRunId != null && jobRunIds.Contains(r.JobRunId.Value))
            .Select(r => new { JobRunId = r.JobRunId!.Value, r.CostMicroUsd })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.JobRunId).ToDictionary(g => g.Key, g => g.Sum(r => r.CostMicroUsd));
    }

    private static JobRunDto ToDto(JobRun r, Job job, Dictionary<Guid, long> costs) => new(
        r.Id, r.JobId, r.TriggerId, r.TriggerKind, r.OccurrenceKey, r.Status, r.Attempt, job.AgentId, r.ThreadId, r.RunId,
        r.StartedAt, r.CompletedAt,
        r.StartedAt is { } started && r.CompletedAt is { } completed ? (long)(completed - started).TotalMilliseconds : null,
        costs.GetValueOrDefault(r.Id), JobInput.From(r.Input).Missed, r.ErrorMessage, r.CreatedAt);

    private static async Task<Ok<CursorPage<JobDto>>> ListAsync(
        Guid? agentId, bool? enabled, bool? archived, int? limit, string? cursor, OtomoDbContext db, CancellationToken ct)
    {
        var page = PageRequest.From(limit, cursor);
        var query = db.Jobs.AsNoTracking().Where(j => archived == true ? j.ArchivedAt != null : j.ArchivedAt == null);
        if (agentId is { } agent)
        {
            query = query.Where(j => j.AgentId == agent);
        }
        if (enabled is { } on)
        {
            query = query.Where(j => j.Enabled == on);
        }
        if (page.After is { } after)
        {
            var afterTime = new DateTimeOffset(after.SortKey, TimeSpan.Zero);
            query = query.Where(j => j.CreatedAt > afterTime || (j.CreatedAt == afterTime && j.Id.CompareTo(after.Id) > 0));
        }
        var rows = await query.OrderBy(j => j.CreatedAt).ThenBy(j => j.Id).Take(page.Limit + 1).ToListAsync(ct);
        var details = await DetailsAsync(db, [.. rows.Take(page.Limit).Select(j => j.Id)], ct);
        return TypedResults.Ok(page.ToPage(rows, j => Cursor.From(j.CreatedAt, j.Id), j => ToDto(j, details)));
    }

    private static async Task<Created<JobDto>> CreateAsync(JobRequest request, HttpResponse response, JobManagementService jobs, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.CreateAsync(Settings(request), ct);
        ETags.Set(response, job.ConcurrencyStamp);
        return TypedResults.Created($"/api/jobs/{job.Id}", await ToDtoAsync(db, job, ct));
    }

    private static async Task<Ok<JobDto>> GetAsync(Guid id, HttpResponse response, JobManagementService jobs, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.FindAsync(id, ct);
        ETags.Set(response, job.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, job, ct));
    }

    private static async Task<Ok<JobDto>> UpdateAsync(
        Guid id, JobRequest request, HttpRequest http, HttpResponse response, JobManagementService jobs, OtomoDbContext db, CancellationToken ct)
    {
        var current = await jobs.FindAsync(id, ct);
        var stamp = ETags.RequireIfMatch(http, current.ConcurrencyStamp);
        var job = await jobs.UpdateAsync(id, Settings(request), stamp, ct);
        ETags.Set(response, job.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, job, ct));
    }

    private static async Task<NoContent> DeleteAsync(Guid id, JobManagementService jobs, CancellationToken ct)
    {
        await jobs.DeleteAsync(id, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<JobDto>> SetEnabledAsync(
        Guid id, SetJobEnabledRequest request, HttpResponse response, JobManagementService jobs, OtomoDbContext db, CancellationToken ct)
    {
        var job = await jobs.SetEnabledAsync(id, request.Enabled, ct);
        ETags.Set(response, job.ConcurrencyStamp);
        return TypedResults.Ok(await ToDtoAsync(db, job, ct));
    }

    private static async Task<NoContent> ArchiveAsync(Guid id, JobManagementService jobs, CancellationToken ct)
    {
        await jobs.ArchiveAsync(id, archived: true, ct);
        return TypedResults.NoContent();
    }

    private static async Task<NoContent> UnarchiveAsync(Guid id, JobManagementService jobs, CancellationToken ct)
    {
        await jobs.ArchiveAsync(id, archived: false, ct);
        return TypedResults.NoContent();
    }

    // ---------- triggers ----------

    private static async Task<Created<JobTriggerDto>> AddTriggerAsync(
        Guid id, JobTriggerRequest request, HttpContext http, JobManagementService jobs, IOptions<OtomoServerOptions> options, CancellationToken ct)
    {
        var saved = await jobs.AddTriggerAsync(id, new JobTriggerSettings(request.Kind, request.CronExpression, request.TimeZone, request.Enabled), ct);
        return TypedResults.Created($"/api/jobs/{id}/triggers/{saved.Trigger.Id}", ToDto(saved.Trigger, WebhookUrl(http, options, id, saved.WebhookToken)));
    }

    private static async Task<Ok<JobTriggerDto>> UpdateTriggerAsync(
        Guid id, Guid triggerId, JobTriggerRequest request, JobManagementService jobs, CancellationToken ct)
    {
        var trigger = await jobs.UpdateTriggerAsync(id, triggerId, new JobTriggerSettings(request.Kind, request.CronExpression, request.TimeZone, request.Enabled), ct);
        return TypedResults.Ok(ToDto(trigger, null));
    }

    private static async Task<NoContent> DeleteTriggerAsync(Guid id, Guid triggerId, JobManagementService jobs, CancellationToken ct)
    {
        await jobs.DeleteTriggerAsync(id, triggerId, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<JobTriggerDto>> RotateTokenAsync(
        Guid id, Guid triggerId, HttpContext http, JobManagementService jobs, IOptions<OtomoServerOptions> options, CancellationToken ct)
    {
        var saved = await jobs.RotateTokenAsync(id, triggerId, ct);
        return TypedResults.Ok(ToDto(saved.Trigger, WebhookUrl(http, options, id, saved.WebhookToken)));
    }

    private static string? WebhookUrl(HttpContext http, IOptions<OtomoServerOptions> options, Guid jobId, string? token)
    {
        if (token is null)
        {
            return null;
        }
        var baseUrl = string.IsNullOrWhiteSpace(options.Value.PublicBaseUrl)
            ? $"{http.Request.Scheme}://{http.Request.Host}"
            : options.Value.PublicBaseUrl;
        return JobManagementService.WebhookUrl(baseUrl, jobId, token);
    }

    // ---------- previews ----------

    private static async Task<Ok<CronPreviewDto>> PreviewCronAsync(
        CronPreviewRequest request, JobManagementService jobs, TimeProvider time, CancellationToken ct)
    {
        var cron = CronSchedule.Parse(request.CronExpression);
        var zone = CronSchedule.Zone(request.TimeZone, await jobs.WorkspaceZoneAsync(ct), time);
        return TypedResults.Ok(new CronPreviewDto(CronSchedule.NextOccurrences(cron, zone, time.GetUtcNow(), 5), zone.Id));
    }

    private static async Task<Ok<RenderPreviewDto>> RenderAsync(
        Guid id, RenderPreviewRequest request, JobManagementService jobs, OtomoDbContext db, TimeProvider time, CancellationToken ct)
    {
        var job = await jobs.FindAsync(id, ct);
        var last = await db.JobRuns.AsNoTracking()
            .Where(r => r.JobId == job.Id && r.CompletedAt != null && r.Status != JobRunStatus.Skipped)
            .OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(ct);
        return TypedResults.Ok(await RenderPreviewAsync(request with
        {
            PromptTemplate = request.PromptTemplate ?? job.PromptTemplate,
            JobName = request.JobName ?? job.Name,
        }, last, jobs, time, ct));
    }

    private static async Task<Ok<RenderPreviewDto>> RenderDraftAsync(
        RenderPreviewRequest request, JobManagementService jobs, TimeProvider time, CancellationToken ct) =>
        TypedResults.Ok(await RenderPreviewAsync(request, null, jobs, time, ct));

    private static async Task<RenderPreviewDto> RenderPreviewAsync(
        RenderPreviewRequest request, JobRun? last, JobManagementService jobs, TimeProvider time, CancellationToken ct)
    {
        var zone = CronSchedule.WorkspaceZone(await jobs.WorkspaceZoneAsync(ct), time);
        var template = request.PromptTemplate ?? "";
        var rendered = JobTemplate.Render(template, new JobTemplateContext
        {
            Now = TimeZoneInfo.ConvertTime(time.GetUtcNow(), zone),
            JobName = request.JobName ?? "",
            TriggerKind = request.TriggerKind.ToString().ToLowerInvariant(),
            LastRunAt = last?.CompletedAt is { } at ? TimeZoneInfo.ConvertTime(at, zone) : null,
            LastRunStatus = last?.Status.ToString().ToLowerInvariant(),
            Variables = JobTemplate.ReadVariables(request.Variables),
            Payload = request.Payload?.DeepClone(),
            HasPayload = request.TriggerKind == JobTriggerKind.Webhook || request.Payload is not null,
        });
        return new RenderPreviewDto(rendered.Text, rendered.Unknown, JobTemplate.RunVariables(template));
    }

    // ---------- mapping ----------

    private static JobSettings Settings(JobRequest r) => new(
        r.AgentId, r.Name, r.Description, r.PromptTemplate, r.ThreadPolicy, r.FixedThreadId, r.OutputTypeId, r.ConcurrencyPolicy,
        r.MaxAttempts, r.TimeoutMinutes, r.Enabled);

    internal sealed record JobDetails(Dictionary<Guid, List<JobTrigger>> Triggers, Dictionary<Guid, JobRun> LastRuns);

    // Triggers and latest runs of the given jobs (which the caller loaded through the filtered <c>Jobs</c> set).
    internal static async Task<JobDetails> DetailsAsync(OtomoDbContext db, Guid[] jobIds, CancellationToken ct)
    {
        var triggers = (await db.JobTriggers.AsNoTracking().Where(t => jobIds.Contains(t.JobId)).OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToListAsync(ct))
            .GroupBy(t => t.JobId).ToDictionary(g => g.Key, g => g.ToList());
        var runs = await db.JobRuns.AsNoTracking()
            .Where(r => jobIds.Contains(r.JobId) && r.Status != JobRunStatus.Queued)
            .GroupBy(r => r.JobId)
            .Select(g => g.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).First())
            .ToListAsync(ct);
        return new JobDetails(triggers, runs.ToDictionary(r => r.JobId));
    }

    internal static async Task<JobDto> ToDtoAsync(OtomoDbContext db, Job job, CancellationToken ct) =>
        ToDto(job, await DetailsAsync(db, [job.Id], ct));

    internal static JobDto ToDto(Job job, JobDetails details)
    {
        var triggers = details.Triggers.GetValueOrDefault(job.Id) ?? [];
        var active = job.Enabled && job.ArchivedAt is null;
        var next = active ? triggers.Where(t => t.Enabled && t.NextFireAt is not null).Select(t => t.NextFireAt).Min() : null;
        var last = details.LastRuns.GetValueOrDefault(job.Id);
        var hasWebhook = triggers.Any(t => t.Kind == JobTriggerKind.Webhook);
        return new JobDto(
            job.Id, job.AgentId, job.Name, job.Description, job.PromptTemplate, job.ThreadPolicy, job.FixedThreadId, job.OutputTypeId,
            job.ConcurrencyPolicy, job.MaxAttempts, job.TimeoutMinutes, job.Enabled, job.ArchivedAt is not null,
            [.. triggers.Select(t => ToDto(t, null))], next,
            last is null ? null : new JobRunSummaryDto(last.Id, last.Status, last.CreatedAt, last.CompletedAt),
            JobTemplate.RunVariables(job.PromptTemplate), JobManagementService.UnknownPlaceholders(job.PromptTemplate, hasWebhook),
            job.CreatedAt, job.UpdatedAt);
    }

    internal static JobTriggerDto ToDto(JobTrigger t, string? webhookUrl) => new(
        t.Id, t.Kind, t.CronExpression, t.TimeZone, t.Enabled, t.Enabled ? t.NextFireAt : null, t.LastFiredAt, t.CreatedAt, webhookUrl);
}
