using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Durable;

namespace Otomo.Runtime.Jobs;

/// <summary>Jobs settings (<c>Otomo:Jobs</c>, spec 16 §8).</summary>
public sealed class JobOptions
{
    public const string Section = "Otomo:Jobs";

    /// <summary>A cron occurrence that fires later than this is a missed occurrence (spec 16 §6.1).</summary>
    public int MissedFireWindowMinutes { get; set; } = 60;
}

/// <summary>Durable state of <see cref="JobCronTaskDefinition"/> (spec 16 §5).</summary>
public sealed class JobCronState
{
    public Guid TriggerId { get; set; }

    /// <summary>The occurrence the task sleeps for (UTC).</summary>
    public DateTimeOffset? NextFireAt { get; set; }

    // ---- beyond spec 16 §5 (see §9.1) ----

    public Guid JobId { get; set; }

    /// <summary>The last occurrence that fired; the next one is after it, even if the clock is behind.</summary>
    public DateTimeOffset? LastOccurrence { get; set; }
}

/// <summary>
/// <c>otomo.job.cron</c> (spec 16 §6.1, JB-04): one task per active cron trigger. <c>wait</c> computes the next occurrence
/// in the trigger's time zone (Cronos, DST-correct) and sleeps until then; <c>fire</c> calls <c>TriggerAsync</c> with the
/// occurrence's UTC instant as its key. An occurrence that fires more than <see cref="JobOptions.MissedFireWindowMinutes"/>
/// late fires once, for the latest missed occurrence, with <c>trigger.missed = true</c>. The task ends when the trigger or
/// its job is disabled, archived or deleted, or another task took over its schedule.
/// </summary>
public sealed class JobCronTaskDefinition(ILogger<JobCronTaskDefinition> log) : TaskDefinition<JobCronState>
{
    public const string Kind = "otomo.job.cron";

    public override string Name => Kind;

    public override string InitialPhase => "wait";

    public override IReadOnlyDictionary<string, PhaseHandler<JobCronState>> Phases => new Dictionary<string, PhaseHandler<JobCronState>>
    {
        ["wait"] = WaitAsync,
        ["fire"] = FireAsync,
    };

    public static JobCronState NewState(Guid jobId, Guid triggerId) => new() { JobId = jobId, TriggerId = triggerId };

    private sealed record Schedule(Cronos.CronExpression Cron, TimeZoneInfo Zone);

    private async Task<PhaseOutcome<JobCronState>> WaitAsync(TaskContext<JobCronState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (await LoadAsync(ctx, ct) is not { } schedule)
        {
            return Stop(ctx);
        }
        var now = ctx.Time.GetUtcNow();
        var after = s.LastOccurrence is { } last && last > now ? last : now;
        s.NextFireAt = CronSchedule.Next(schedule.Cron, schedule.Zone, after);
        ctx.Tx.Project(new JobTriggerScheduled(s.TriggerId, s.NextFireAt, ctx.TaskId));
        if (s.NextFireAt is not { } next)
        {
            // An expression without future occurrences (e.g. 30 February).
            return PhaseOutcome<JobCronState>.Complete(s);
        }
        return PhaseOutcome<JobCronState>.Sleep("fire", s, next);
    }

    private async Task<PhaseOutcome<JobCronState>> FireAsync(TaskContext<JobCronState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (await LoadAsync(ctx, ct) is not { } schedule)
        {
            return Stop(ctx);
        }
        var now = ctx.Time.GetUtcNow();
        var scheduled = s.NextFireAt ?? now;
        if (now < scheduled)
        {
            // Woken early (it should not happen): sleep again.
            return PhaseOutcome<JobCronState>.Sleep("fire", s, scheduled);
        }
        var window = TimeSpan.FromMinutes(Math.Max(0, ctx.Services.GetRequiredService<IOptions<JobOptions>>().Value.MissedFireWindowMinutes));
        var missed = now - scheduled > window;
        // Of several missed occurrences only the latest fires.
        var occurrence = missed ? CronSchedule.Previous(schedule.Cron, schedule.Zone, now) ?? scheduled : scheduled;
        if (s.LastOccurrence is { } last && occurrence <= last)
        {
            occurrence = scheduled;
        }
        var input = new JobInput { Missed = missed }.ToJson();
        var jobs = ctx.Services.GetRequiredService<IJobService>();
        try
        {
            var run = await jobs.TriggerAsync(new JobOccurrence(s.JobId, JobTriggerKind.Cron, CronSchedule.OccurrenceKey(occurrence), input, s.TriggerId), ct);
            log.LogInformation("Cron trigger {TriggerId} fired for {Occurrence} (missed: {Missed}): job run {JobRunId} {Status}",
                s.TriggerId, occurrence, missed, run.Id, run.Status);
        }
        catch (OtomoException ex) when (ex.ErrorCode == JobErrors.JobNotFound)
        {
            return Stop(ctx);
        }
        s.LastOccurrence = occurrence;
        var next = CronSchedule.Next(schedule.Cron, schedule.Zone, occurrence > now ? occurrence : now);
        ctx.Tx.Project(new JobTriggerFired(s.TriggerId, now, next));
        return PhaseOutcome<JobCronState>.Next("wait", s);
    }

    /// <summary>The trigger's schedule while this task is in charge of it; null when it should end.</summary>
    private static async Task<Schedule?> LoadAsync(TaskContext<JobCronState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var jobs = ctx.Services.GetRequiredService<IJobStore>();
        var trigger = await jobs.GetTriggerAsync(s.TriggerId, ct);
        var job = trigger is null ? null : await jobs.GetJobAsync(trigger.JobId, ct);
        if (trigger is null || job is null || trigger.Kind != JobTriggerKind.Cron || !trigger.Enabled || !job.Enabled || job.ArchivedAt is not null
            || (trigger.DurableTaskId is { } owner && owner != ctx.TaskId))
        {
            return null;
        }
        var workspace = await ctx.Services.GetRequiredService<IRuntimeStore>().GetWorkspaceAsync(ct);
        try
        {
            return new Schedule(CronSchedule.Parse(trigger.CronExpression), CronSchedule.Zone(trigger.TimeZone, workspace?.Settings.TimeZone, ctx.Time));
        }
        catch (OtomoException)
        {
            // Stored expressions are validated; a zone the server no longer knows ends the schedule.
            return null;
        }
    }

    private static PhaseOutcome<JobCronState> Stop(TaskContext<JobCronState> ctx) => PhaseOutcome<JobCronState>.Complete(ctx.State);
}
