using System.Text.Json.Nodes;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;

namespace Otomo.Runtime.Jobs;

/// <summary>
/// <c>TriggerAsync</c> (spec 16 §6.3, JB-03): one job run per occurrence key, then the concurrency policy. Every trigger
/// writes the job's <see cref="JobSlotsDoc"/> with its version in the same commit as the job run, so two triggers of one job
/// never decide on the same state; the unique <c>(JobId, OccurrenceKey)</c> index is the backstop.
/// </summary>
public sealed class JobService(
    IJobStore jobs, IRuntimeStore store, DurableHarness harness, IDurableStorage storage, JobRunTaskDefinition runTask, TimeProvider time) : IJobService
{
    public const int MaxOccurrenceKeyLength = 200;
    private const int CommitAttempts = 10;

    public Task<JobRun> TriggerAsync(Guid jobId, JobTriggerKind kind, string occurrenceKey, JsonObject input, CancellationToken ct) =>
        TriggerAsync(new JobOccurrence(jobId, kind, occurrenceKey, input), ct);

    public async Task<JobRun> TriggerAsync(JobOccurrence occurrence, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        var key = occurrence.OccurrenceKey;
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxOccurrenceKeyLength)
        {
            throw OtomoException.Validation(JobErrors.InvalidOccurrenceKey, $"The occurrence key must have 1 to {MaxOccurrenceKeyLength} characters.");
        }
        for (var attempt = 1; ; attempt++)
        {
            var job = await jobs.GetJobAsync(occurrence.JobId, ct) ?? throw NotFound();
            // The slots doc first: a trigger of the same occurrence that commits after this read changes its version, so
            // this commit fails with a conflict and the next round finds that job run (no race into the unique index).
            var doc = await storage.GetStateDocAsync(job.Id, JobDocs.Slots, ct);
            if (await jobs.FindJobRunAsync(job.Id, key, ct) is { } existing)
            {
                return existing;
            }
            var slots = await PruneAsync(JobSlotsDoc.Read(doc), ct);
            var agent = await store.GetAgentAsync(job.AgentId, ct);
            var now = time.GetUtcNow();
            var jobRunId = Guid.CreateVersion7(now);

            // A lost update can leave runs waiting with nothing running: start the oldest first (D28).
            var start = new List<Guid>();
            if (slots.Running.Count == 0 && slots.Waiting.Count > 0)
            {
                start.Add(slots.Waiting[0]);
                slots.Running.Add(slots.Waiting[0]);
                slots.Waiting.RemoveAt(0);
            }
            var status = JobRunStatus.Queued;
            var error = JobStatuses.SkipReason(job, agent);
            if (error is not null)
            {
                status = JobRunStatus.Skipped;
            }
            else if (slots.Running.Count == 0 || job.ConcurrencyPolicy == JobConcurrencyPolicy.Allow)
            {
                slots.Running.Add(jobRunId);
                start.Add(jobRunId);
            }
            else if (job.ConcurrencyPolicy == JobConcurrencyPolicy.Skip)
            {
                status = JobRunStatus.Skipped;
                error = "Another run of this job was still active.";
            }
            else
            {
                slots.Waiting.Add(jobRunId);
            }

            try
            {
                await harness.CommitAsync(tx =>
                {
                    tx.SetStateDoc(job.Id, JobDocs.Slots, slots, doc?.Version ?? 0);
                    tx.Project(new JobRunCreated(jobRunId, job.Id, occurrence.TriggerId, occurrence.Kind, key, status, occurrence.Input, now, error));
                    foreach (var id in start)
                    {
                        tx.StartTask(runTask, JobRunTaskDefinition.NewState(job.Id, id), JobRunTaskDefinition.StartOptions(id));
                    }
                    JobEvents.EmitJobRun(tx, job.Id, jobRunId, status);
                }, ct);
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < CommitAttempts)
            {
                // Another trigger or an ending run of this job changed its slots at the same moment: decide again.
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DurableCommitException { Failure: CommitFailure.StateDocConflict })
            {
                // The unique (JobId, OccurrenceKey) index caught a concurrent trigger of the same occurrence.
                if (await jobs.FindJobRunAsync(job.Id, key, ct) is { } raced)
                {
                    return raced;
                }
                if (attempt < CommitAttempts && IsDatabaseError(ex))
                {
                    // A busy or locked database (SQLite under load): nothing was written, decide again.
                    continue;
                }
                throw;
            }
            return await jobs.GetJobRunAsync(jobRunId, ct) ?? throw new InvalidOperationException("The job run was not recorded.");
        }
    }

    public async Task<JobRun> CancelAsync(Guid jobId, Guid jobRunId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var jobRun = await jobs.GetJobRunAsync(jobRunId, ct);
            if (jobRun is null || jobRun.JobId != jobId)
            {
                throw OtomoException.NotFound(JobErrors.JobRunNotFound, "The job run does not exist.");
            }
            if (jobRun.Status.IsTerminal())
            {
                throw OtomoException.Conflict(JobErrors.JobRunEnded, "The job run has already ended.");
            }
            if (await harness.GetTaskAsync(jobRunId, ct) is not null)
            {
                // The task's OnAbortAsync ends the job run, its run (a child task, or a queued run) and starts the next.
                await harness.CancelTaskAsync(jobRunId, "Cancelled by the user.", ct);
                return await jobs.GetJobRunAsync(jobRunId, ct) ?? jobRun;
            }

            // Waiting behind an active run (Queue policy): no task yet.
            var doc = await storage.GetStateDocAsync(jobId, JobDocs.Slots, ct);
            var slots = JobSlotsDoc.Read(doc);
            var now = time.GetUtcNow();
            slots.Waiting.Remove(jobRunId);
            slots.Running.Remove(jobRunId);
            try
            {
                await harness.CommitAsync(tx =>
                {
                    tx.SetStateDoc(jobId, JobDocs.Slots, slots, doc?.Version ?? 0);
                    tx.Project(new JobRunChanged(jobRunId, JobRunStatus.Cancelled, CompletedAt: now, ErrorMessage: "Cancelled by the user."));
                    JobEvents.EmitJobRun(tx, jobId, jobRunId, JobRunStatus.Cancelled);
                }, ct);
                return await jobs.GetJobRunAsync(jobRunId, ct) ?? jobRun;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < CommitAttempts)
            {
                // It may have started at the same moment; look again.
            }
        }
    }

    /// <summary>Drops running entries whose task has ended (or never existed) and waiting entries that are no longer queued.</summary>
    private async Task<JobSlotsDoc> PruneAsync(JobSlotsDoc slots, CancellationToken ct)
    {
        var running = new List<Guid>();
        foreach (var id in slots.Running.Distinct())
        {
            if (await storage.GetTaskAsync(id, ct) is { } task && !task.Status.IsTerminal())
            {
                running.Add(id);
            }
        }
        var waiting = new List<Guid>();
        foreach (var id in slots.Waiting.Distinct())
        {
            if (!running.Contains(id) && await jobs.GetJobRunAsync(id, ct) is { Status: JobRunStatus.Queued })
            {
                waiting.Add(id);
            }
        }
        return new JobSlotsDoc(running, waiting);
    }

    private static bool IsDatabaseError(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Data.Common.DbException)
            {
                return true;
            }
        }
        return false;
    }

    private static OtomoException NotFound() => OtomoException.NotFound(JobErrors.JobNotFound, "The job does not exist.");
}
