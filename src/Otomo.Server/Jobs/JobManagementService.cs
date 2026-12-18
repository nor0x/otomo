using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;
using Otomo.Server.Auth;

namespace Otomo.Server.Jobs;

/// <summary>What a job is created or updated with (spec 16 §4, spec 02 §4.9).</summary>
public sealed record JobSettings(
    Guid AgentId,
    string Name,
    string? Description,
    string PromptTemplate,
    JobThreadPolicy ThreadPolicy,
    Guid? FixedThreadId,
    Guid? OutputTypeId,
    JobConcurrencyPolicy ConcurrencyPolicy,
    int MaxAttempts,
    int TimeoutMinutes,
    bool Enabled);

/// <summary>What a trigger is created or updated with; cron fields are ignored for other kinds.</summary>
public sealed record JobTriggerSettings(JobTriggerKind Kind, string? CronExpression, string? TimeZone, bool Enabled);

/// <summary>A trigger and, right after it was created or rotated, its webhook token (never stored or shown again).</summary>
public sealed record SavedTrigger(JobTrigger Trigger, string? WebhookToken);

/// <summary>
/// Jobs and their triggers (spec 16 §5.1, JB-01): validation, CRUD, archive, webhook tokens. Every lookup goes through the
/// workspace-filtered <c>Jobs</c> set; triggers and runs are reached only through their job (D29).
/// </summary>
public sealed class JobManagementService(OtomoDbContext db, IJobScheduler scheduler, TimeProvider time)
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxAttemptsLimit = 10;
    public const int MaxTimeoutMinutes = 24 * 60;
    public const int MaxTriggersPerJob = 20;

    public async Task<Job> FindAsync(Guid id, CancellationToken ct, bool tracking = false)
    {
        var query = tracking ? db.Jobs : db.Jobs.AsNoTracking();
        return await query.FirstOrDefaultAsync(j => j.Id == id, ct)
            ?? throw OtomoException.NotFound("job_not_found", "The job does not exist.");
    }

    public async Task<List<JobTrigger>> TriggersAsync(Guid jobId, CancellationToken ct) =>
        await (from trigger in db.JobTriggers.AsNoTracking()
               join job in db.Jobs on trigger.JobId equals job.Id
               where job.Id == jobId
               orderby trigger.CreatedAt, trigger.Id
               select trigger).ToListAsync(ct);

    public async Task<Job> CreateAsync(JobSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var job = new Job();
        await ApplyAsync(job, settings, ct);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        return job;
    }

    public async Task<Job> UpdateAsync(Guid id, JobSettings settings, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var job = await FindAsync(id, ct, tracking: true);
        db.Entry(job).Property(j => j.ConcurrencyStamp).OriginalValue = ifMatch;
        var wasEnabled = job.Enabled;
        await ApplyAsync(job, settings, ct);
        db.Entry(job).State = EntityState.Modified; // always a new ETag, even when nothing changed
        await db.SaveChangesAsync(ct);
        if (wasEnabled != job.Enabled)
        {
            await scheduler.SyncJobAsync(job.Id, ct);
        }
        return job;
    }

    public async Task<Job> SetEnabledAsync(Guid id, bool enabled, CancellationToken ct)
    {
        var job = await FindAsync(id, ct, tracking: true);
        if (job.Enabled != enabled)
        {
            job.Enabled = enabled;
            await db.SaveChangesAsync(ct);
            await scheduler.SyncJobAsync(job.Id, ct);
        }
        return job;
    }

    public async Task ArchiveAsync(Guid id, bool archived, CancellationToken ct)
    {
        var job = await FindAsync(id, ct, tracking: true);
        if ((job.ArchivedAt is not null) == archived)
        {
            return;
        }
        job.ArchivedAt = archived ? time.GetUtcNow() : null;
        await db.SaveChangesAsync(ct);
        await scheduler.SyncJobAsync(job.Id, ct);
    }

    /// <summary>Deletes an archived job with its triggers and history; its threads stay.</summary>
    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var job = await FindAsync(id, ct, tracking: true);
        if (job.ArchivedAt is null)
        {
            throw OtomoException.Conflict("job_not_archived", "Archive the job before deleting it.");
        }
        if (await db.JobRuns.AnyAsync(r => r.JobId == job.Id && (r.Status == JobRunStatus.Queued || r.Status == JobRunStatus.Running), ct))
        {
            throw OtomoException.Conflict("job_busy", "The job still has queued or running runs. Cancel them first.");
        }
        await scheduler.SyncJobAsync(job.Id, ct, deleting: true);
        db.Jobs.Remove(job);
        await db.SaveChangesAsync(ct);
    }

    // ---------- triggers ----------

    public async Task<SavedTrigger> AddTriggerAsync(Guid jobId, JobTriggerSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var job = await FindAsync(jobId, ct);
        if (await db.JobTriggers.CountAsync(t => t.JobId == job.Id, ct) >= MaxTriggersPerJob)
        {
            throw OtomoException.Validation("too_many_triggers", $"A job has at most {MaxTriggersPerJob} triggers.");
        }
        if (!Enum.IsDefined(settings.Kind))
        {
            throw OtomoException.Validation("invalid_trigger_kind", "kind must be Cron, Webhook or Manual.");
        }
        var trigger = new JobTrigger { JobId = job.Id, Kind = settings.Kind, Enabled = settings.Enabled };
        string? token = null;
        switch (settings.Kind)
        {
            case JobTriggerKind.Cron:
                await ApplyCronAsync(trigger, settings, ct);
                break;
            case JobTriggerKind.Webhook:
                token = NewWebhookToken(trigger);
                break;
        }
        db.JobTriggers.Add(trigger);
        await db.SaveChangesAsync(ct);
        await scheduler.SyncTriggerAsync(job.Id, trigger.Id, ct);
        return new SavedTrigger(await FindTriggerAsync(job.Id, trigger.Id, ct), token);
    }

    public async Task<JobTrigger> UpdateTriggerAsync(Guid jobId, Guid triggerId, JobTriggerSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var trigger = await FindTriggerAsync(jobId, triggerId, ct, tracking: true);
        if (settings.Kind != trigger.Kind)
        {
            throw OtomoException.Validation("trigger_kind_immutable", "A trigger's kind cannot change. Add a new trigger instead.");
        }
        if (trigger.Kind == JobTriggerKind.Cron)
        {
            await ApplyCronAsync(trigger, settings, ct);
        }
        trigger.Enabled = settings.Enabled;
        await db.SaveChangesAsync(ct);
        await scheduler.SyncTriggerAsync(jobId, triggerId, ct);
        return await FindTriggerAsync(jobId, triggerId, ct);
    }

    public async Task DeleteTriggerAsync(Guid jobId, Guid triggerId, CancellationToken ct)
    {
        var trigger = await FindTriggerAsync(jobId, triggerId, ct, tracking: true);
        await scheduler.SyncTriggerAsync(jobId, triggerId, ct, deleting: true);
        db.JobTriggers.Remove(trigger);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A new token for a webhook trigger; the old URL stops working at once.</summary>
    public async Task<SavedTrigger> RotateTokenAsync(Guid jobId, Guid triggerId, CancellationToken ct)
    {
        var trigger = await FindTriggerAsync(jobId, triggerId, ct, tracking: true);
        if (trigger.Kind != JobTriggerKind.Webhook)
        {
            throw OtomoException.Validation("not_a_webhook", "Only webhook triggers have a token.");
        }
        var token = NewWebhookToken(trigger);
        await db.SaveChangesAsync(ct);
        return new SavedTrigger(trigger, token);
    }

    public async Task<JobTrigger> FindTriggerAsync(Guid jobId, Guid triggerId, CancellationToken ct, bool tracking = false)
    {
        var triggers = tracking ? db.JobTriggers : db.JobTriggers.AsNoTracking();
        return await (from trigger in triggers
                      join job in db.Jobs on trigger.JobId equals job.Id
                      where job.Id == jobId && trigger.Id == triggerId
                      select trigger).FirstOrDefaultAsync(ct)
            ?? throw OtomoException.NotFound("trigger_not_found", "The trigger does not exist.");
    }

    /// <summary>32 random bytes, base64url; only the SHA-256 is stored (spec 16 §6.2).</summary>
    private static string NewWebhookToken(JobTrigger trigger)
    {
        var token = AuthTokens.Generate("");
        trigger.WebhookTokenHash = AuthTokens.Hash(token);
        return token;
    }

    private async Task ApplyCronAsync(JobTrigger trigger, JobTriggerSettings settings, CancellationToken ct)
    {
        var cron = CronSchedule.Parse(settings.CronExpression);
        var zoneName = string.IsNullOrWhiteSpace(settings.TimeZone) ? null : settings.TimeZone.Trim();
        var zone = CronSchedule.Zone(zoneName, await WorkspaceZoneAsync(ct), time);
        trigger.CronExpression = settings.CronExpression!.Trim();
        trigger.TimeZone = zoneName;
        trigger.NextFireAt = settings.Enabled ? CronSchedule.Next(cron, zone, time.GetUtcNow()) : null;
    }

    public async Task<string?> WorkspaceZoneAsync(CancellationToken ct) =>
        await db.Workspaces.AsNoTracking().Where(w => w.Id == db.CurrentWorkspaceId).Select(w => w.Settings.TimeZone).FirstOrDefaultAsync(ct);

    // ---------- validation ----------

    private async Task ApplyAsync(Job job, JobSettings s, CancellationToken ct)
    {
        var name = (s.Name ?? "").Trim();
        if (name.Length is 0 or > MaxNameLength)
        {
            throw OtomoException.Validation("invalid_name", $"A job needs a name of at most {MaxNameLength} characters.");
        }
        var description = (s.Description ?? "").Trim();
        if (description.Length > MaxDescriptionLength)
        {
            throw OtomoException.Validation("invalid_description", $"A description has at most {MaxDescriptionLength} characters.");
        }
        if (string.IsNullOrWhiteSpace(s.PromptTemplate) || s.PromptTemplate.Length > JobTemplate.MaxTemplateLength)
        {
            throw OtomoException.Validation("invalid_prompt_template", $"A job needs a prompt template of at most {JobTemplate.MaxTemplateLength} characters.");
        }
        if (!Enum.IsDefined(s.ThreadPolicy) || !Enum.IsDefined(s.ConcurrencyPolicy))
        {
            throw OtomoException.Validation("invalid_policy", "Unknown thread or concurrency policy.");
        }
        if (s.MaxAttempts is < 1 or > MaxAttemptsLimit)
        {
            throw OtomoException.Validation("invalid_max_attempts", $"maxAttempts must be between 1 and {MaxAttemptsLimit}.");
        }
        if (s.TimeoutMinutes is < 1 or > MaxTimeoutMinutes)
        {
            throw OtomoException.Validation("invalid_timeout", $"timeoutMinutes must be between 1 and {MaxTimeoutMinutes}.");
        }
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == s.AgentId, ct);
        if (agent is null || agent.ArchivedAt is not null)
        {
            throw OtomoException.Validation("invalid_agent", "The agent does not exist or is archived.");
        }
        Guid? fixedThread = null;
        if (s.ThreadPolicy == JobThreadPolicy.FixedThread)
        {
            if (s.FixedThreadId is not { } threadId
                || !await db.Threads.AsNoTracking().AnyAsync(t => t.Id == threadId && t.AgentId == agent.Id && t.ArchivedAt == null, ct))
            {
                throw OtomoException.Validation("invalid_thread", "A fixed thread must be an active thread of the job's agent.");
            }
            fixedThread = threadId;
        }
        if (s.OutputTypeId is { } outputTypeId && !await db.OutputTypes.AsNoTracking().AnyAsync(o => o.Id == outputTypeId, ct))
        {
            throw OtomoException.Validation("invalid_output_type", "The output type does not exist.");
        }
        job.AgentId = agent.Id;
        job.Name = name;
        job.Description = description;
        job.PromptTemplate = s.PromptTemplate;
        job.ThreadPolicy = s.ThreadPolicy;
        job.FixedThreadId = fixedThread;
        job.OutputTypeId = s.OutputTypeId;
        job.ConcurrencyPolicy = s.ConcurrencyPolicy;
        job.MaxAttempts = s.MaxAttempts;
        job.TimeoutMinutes = s.TimeoutMinutes;
        job.Enabled = s.Enabled;
    }

    /// <summary>
    /// Placeholders that never get a value: not built-in, not a run variable, and not the payload (or the payload without a
    /// webhook trigger). They render empty (spec 16 §4).
    /// </summary>
    public static IReadOnlyList<string> UnknownPlaceholders(string template, bool hasWebhook) =>
        [.. JobTemplate.Placeholders(template).Where(n =>
            !JobTemplate.IsBuiltIn(n) && !JobTemplate.IsRunVariableName(n) && !(hasWebhook && JobTemplate.IsPayload(n)))];

    /// <summary>The URL of a webhook trigger with its token (shown once).</summary>
    public static string WebhookUrl(string baseUrl, Guid jobId, string token) => $"{baseUrl.TrimEnd('/')}/api/hooks/{jobId}/{token}";
}
