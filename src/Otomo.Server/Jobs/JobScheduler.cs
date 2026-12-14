using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;

namespace Otomo.Server.Jobs;

/// <summary>Keeps the schedules of a job's cron triggers in step with the job and its triggers (spec 16 §6.1).</summary>
public interface IJobScheduler
{
    /// <summary>After a trigger was added, changed, or before it is deleted.</summary>
    Task SyncTriggerAsync(Guid jobId, Guid triggerId, CancellationToken ct, bool deleting = false);

    /// <summary>After the job was enabled, disabled, archived or unarchived, or before it is deleted.</summary>
    Task SyncJobAsync(Guid jobId, CancellationToken ct, bool deleting = false);

    /// <summary>After the workspace time zone changed: reschedules every active cron trigger that has no zone of its own (spec 20 ST-01).</summary>
    Task SyncWorkspaceZoneAsync(CancellationToken ct);
}

/// <summary>
/// Starts one <c>otomo.job.cron</c> task per active cron trigger (enabled trigger of an enabled, not archived job) and
/// cancels it when that changes. A changed trigger gets a new task; the trigger row names the task in charge
/// (<c>DurableTaskId</c>), so an old task that has not seen its cancel yet ends without firing.
/// </summary>
internal sealed class JobScheduler(OtomoDbContext db, DurableHarness harness, JobCronTaskDefinition cronTask, TimeProvider time) : IJobScheduler
{
    public async Task SyncTriggerAsync(Guid jobId, Guid triggerId, CancellationToken ct, bool deleting = false)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        var trigger = await db.JobTriggers.AsNoTracking().FirstOrDefaultAsync(t => t.Id == triggerId && t.JobId == jobId, ct);
        if (job is not null && trigger is not null)
        {
            await SyncAsync(job, trigger, deleting, ct);
        }
    }

    public async Task SyncJobAsync(Guid jobId, CancellationToken ct, bool deleting = false)
    {
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null)
        {
            return;
        }
        foreach (var trigger in await db.JobTriggers.AsNoTracking().Where(t => t.JobId == jobId && t.Kind == JobTriggerKind.Cron).ToListAsync(ct))
        {
            await SyncAsync(job, trigger, deleting, ct);
        }
    }

    public async Task SyncWorkspaceZoneAsync(CancellationToken ct)
    {
        // Triggers are reached through the filtered jobs (D29).
        var affected = await (
            from j in db.Jobs.AsNoTracking()
            where j.Enabled && j.ArchivedAt == null
            join t in db.JobTriggers.AsNoTracking() on j.Id equals t.JobId
            where t.Enabled && t.Kind == JobTriggerKind.Cron && (t.TimeZone == null || t.TimeZone == "")
            select new { Job = j, Trigger = t }).ToListAsync(ct);
        foreach (var item in affected)
        {
            await SyncAsync(item.Job, item.Trigger, deleting: false, ct);
        }
    }

    private async Task SyncAsync(Job job, JobTrigger trigger, bool deleting, CancellationToken ct)
    {
        if (trigger.Kind != JobTriggerKind.Cron)
        {
            return;
        }
        if (trigger.DurableTaskId is { } previous)
        {
            await harness.CancelTaskAsync(previous, "The trigger's schedule changed.", ct);
        }
        var active = !deleting && trigger.Enabled && job.Enabled && job.ArchivedAt is null;
        if (!active)
        {
            if (!deleting)
            {
                await harness.CommitAsync(tx => tx.Project(new JobTriggerScheduled(trigger.Id, null, null)), ct);
            }
            return;
        }
        var workspaceZone = await db.Workspaces.AsNoTracking().Where(w => w.Id == db.CurrentWorkspaceId).Select(w => w.Settings.TimeZone).FirstOrDefaultAsync(ct);
        var next = CronSchedule.Next(CronSchedule.Parse(trigger.CronExpression), CronSchedule.Zone(trigger.TimeZone, workspaceZone, time), time.GetUtcNow());
        var taskId = Guid.CreateVersion7(time.GetUtcNow());
        await harness.CommitAsync(tx =>
        {
            tx.StartTask(cronTask, JobCronTaskDefinition.NewState(job.Id, trigger.Id), new StartTaskOptions(TaskId: taskId));
            tx.Project(new JobTriggerScheduled(trigger.Id, next, taskId));
        }, ct);
    }
}
