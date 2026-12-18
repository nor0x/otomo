using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Persistence;
using Otomo.Runtime.Jobs;

namespace Otomo.Server.Jobs;

/// <summary>
/// Job reads for the runtime (no tracking). Jobs are workspace-filtered; triggers, job runs and runs are only found through
/// a job of the workspace (D29).
/// </summary>
internal sealed class EfJobStore(OtomoDbContext db) : IJobStore
{
    public Task<Job?> GetJobAsync(Guid jobId, CancellationToken ct) =>
        db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct);

    public Task<JobTrigger?> GetTriggerAsync(Guid triggerId, CancellationToken ct) =>
        (from trigger in db.JobTriggers.AsNoTracking()
         join job in db.Jobs on trigger.JobId equals job.Id
         where trigger.Id == triggerId
         select trigger).FirstOrDefaultAsync(ct);

    public Task<JobRun?> GetJobRunAsync(Guid jobRunId, CancellationToken ct) =>
        (from run in db.JobRuns.AsNoTracking()
         join job in db.Jobs on run.JobId equals job.Id
         where run.Id == jobRunId
         select run).FirstOrDefaultAsync(ct);

    public Task<JobRun?> FindJobRunAsync(Guid jobId, string occurrenceKey, CancellationToken ct) =>
        (from run in db.JobRuns.AsNoTracking()
         join job in db.Jobs on run.JobId equals job.Id
         where run.JobId == jobId && run.OccurrenceKey == occurrenceKey
         select run).FirstOrDefaultAsync(ct);

    public async Task<JobRun?> GetPreviousRunAsync(Guid jobId, Guid jobRunId, CancellationToken ct)
    {
        var current = await GetJobRunAsync(jobRunId, ct);
        var before = current?.CreatedAt ?? DateTimeOffset.MaxValue;
        var ended = new[] { JobRunStatus.Succeeded, JobRunStatus.Failed, JobRunStatus.Cancelled };
        return await (from run in db.JobRuns.AsNoTracking()
                      join job in db.Jobs on run.JobId equals job.Id
                      where run.JobId == jobId && run.Id != jobRunId && ended.Contains(run.Status) && run.CreatedAt <= before
                      orderby run.CreatedAt descending, run.Id descending
                      select run).FirstOrDefaultAsync(ct);
    }

    public Task<Run?> GetRunAsync(Guid runId, CancellationToken ct) =>
        db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct);
}
