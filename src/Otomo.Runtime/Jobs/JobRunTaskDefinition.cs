using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Runtime.Notifications;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Threads;

namespace Otomo.Runtime.Jobs;

/// <summary>Durable state of <see cref="JobRunTaskDefinition"/> (spec 16 §5). The job run's ID is also its task's ID.</summary>
public sealed class JobRunState
{
    public Guid JobRunId { get; set; }

    /// <summary>The run of the current attempt, chosen before it is submitted (the submission's intent).</summary>
    public Guid? RunId { get; set; }

    public int Attempt { get; set; } = 1;

    // ---- beyond spec 16 §5 (see §9.1) ----

    public Guid JobId { get; set; }

    /// <summary>The job run's thread, chosen once: retries run in the same thread.</summary>
    public Guid? ThreadId { get; set; }

    public Guid? AgentId { get; set; }

    /// <summary>When the current attempt was submitted; its timeout counts from here.</summary>
    public DateTimeOffset? AttemptStartedAt { get; set; }

    /// <summary>How the job run ends; set before <c>finish</c>.</summary>
    public JobRunStatus? Outcome { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>The end is committed; <c>OnAbortAsync</c> has nothing left to do.</summary>
    public bool Finalized { get; set; }
}

/// <summary>
/// <c>otomo.job.run</c> (spec 16 §6.4, JB-05): <c>submit</c> renders the prompt, picks the thread and submits it through the
/// thread's router, which starts the run as a child of this task (D26); <c>wait</c> sleeps until the run ends or the attempt
/// times out, and retries failed runs with a backoff; <c>finish</c> ends the job run and starts the next queued one (D28).
/// </summary>
public sealed class JobRunTaskDefinition(ILogger<JobRunTaskDefinition> log) : TaskDefinition<JobRunState>
{
    public const string Kind = "otomo.job.run";
    private const int SubmitAttempts = 5;
    private const int CommitAttempts = 10;

    /// <summary>The wait before attempt <c>n + 1</c> is <c>n</c> times this (spec 16 §6.4).</summary>
    public static readonly TimeSpan RetryBackoff = TimeSpan.FromMinutes(1);

    public override string Name => Kind;

    public override string InitialPhase => "submit";

    public override IReadOnlyDictionary<string, PhaseHandler<JobRunState>> Phases => new Dictionary<string, PhaseHandler<JobRunState>>
    {
        ["submit"] = SubmitAsync,
        ["wait"] = WaitAsync,
        ["finish"] = FinishAsync,
    };

    public static JobRunState NewState(Guid jobId, Guid jobRunId) => new() { JobId = jobId, JobRunId = jobRunId };

    public static StartTaskOptions StartOptions(Guid jobRunId) => new(TaskId: jobRunId);

    /// <summary>The submission's request ID (D27): one per job run and attempt, so a rerun never submits twice.</summary>
    public static string RequestId(Guid jobRunId, int attempt) => string.Create(CultureInfo.InvariantCulture, $"job:{jobRunId:N}:{attempt}");

    // ---------- submit ----------

    private async Task<PhaseOutcome<JobRunState>> SubmitAsync(TaskContext<JobRunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var jobs = ctx.Services.GetRequiredService<IJobStore>();
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var job = await jobs.GetJobAsync(s.JobId, ct);
        var jobRun = await jobs.GetJobRunAsync(s.JobRunId, ct);
        if (job is null || jobRun is null)
        {
            return End(s, JobRunStatus.Failed, "The job no longer exists.");
        }
        s.AgentId = job.AgentId;

        if (s.RunId is null)
        {
            var agent = await store.GetAgentAsync(job.AgentId, ct);
            if (s.Attempt == 1 && s.ThreadId is null && JobStatuses.SkipReason(job, agent) is { } reason)
            {
                // Disabled or archived while this run waited for its turn.
                return End(s, JobRunStatus.Skipped, reason);
            }
            var now = ctx.Time.GetUtcNow();
            var workspace = await store.GetWorkspaceAsync(ct);
            var zone = CronSchedule.WorkspaceZone(workspace?.Settings.TimeZone, ctx.Time);
            AgentThread? newThread = null;
            if (s.ThreadId is null)
            {
                if (job.ThreadPolicy == JobThreadPolicy.FixedThread)
                {
                    var fixedThread = job.FixedThreadId is { } fixedId ? await store.GetThreadAsync(fixedId, ct) : null;
                    if (fixedThread is null || fixedThread.AgentId != job.AgentId || fixedThread.ArchivedAt is not null)
                    {
                        return End(s, JobRunStatus.Failed, "The job's thread does not exist anymore or is archived.");
                    }
                    s.ThreadId = fixedThread.Id;
                }
                else
                {
                    var date = TimeZoneInfo.ConvertTime(now, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    newThread = new AgentThread
                    {
                        Id = Guid.CreateVersion7(now),
                        AgentId = job.AgentId,
                        Title = Truncate($"{job.Name} · {date}", 200),
                        Origin = ThreadOrigin.Job,
                        JobId = job.Id,
                        CreatedAt = now,
                    };
                    s.ThreadId = newThread.Id;
                }
            }
            s.RunId = Guid.CreateVersion7(now);
            s.AttemptStartedAt = now;
            var threadId = s.ThreadId.Value;
            var runId = s.RunId.Value;
            var startedAt = jobRun.StartedAt ?? now;
            // The intent: thread, run ID and attempt are committed before the submission (phase contract rule 2).
            await ctx.CommitNowAsync(tx =>
            {
                if (newThread is not null)
                {
                    tx.CreateConversation(newThread.Id);
                    tx.Project(new ThreadCreated(newThread.Id, newThread.AgentId, newThread.Title, ThreadOrigin.Job, null, null, job.Id));
                    ThreadEvents.EmitThreadUpdated(tx, newThread);
                }
                tx.Project(new JobRunChanged(s.JobRunId, JobRunStatus.Running, s.Attempt, threadId, runId, startedAt));
                JobEvents.EmitJobRun(tx, s.JobId, s.JobRunId, JobRunStatus.Running);
            }, s, ct);
        }

        var text = await RenderAsync(ctx, job, jobRun, ct);
        var payload = new ThreadSubmission
        {
            Text = text,
            Mode = SubmissionMode.Queue,
            RunId = s.RunId.Value,
            ParentTaskId = ctx.TaskId,
            JobRunId = s.JobRunId,
            OutputTypeId = job.OutputTypeId,
        }.ToJson();
        var type = jobRun.TriggerKind == JobTriggerKind.Webhook ? SubmissionTypes.WebhookPrompt : SubmissionTypes.JobPrompt;
        var harness = ctx.Services.GetRequiredService<DurableHarness>();
        SubmitResult result;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                result = await harness.SubmitAsync(s.ThreadId!.Value, new SubmissionRequest(RequestId(s.JobRunId, s.Attempt), type, payload), ct);
                break;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < SubmitAttempts)
            {
                // The thread's active run changed its queue at the same moment; route again.
            }
        }
        if (result.Status == SubmissionStatus.Rejected)
        {
            var message = result.Result?["message"]?.GetValue<string>() ?? "The thread rejected the job's prompt.";
            log.LogInformation("Job run {JobRunId} was rejected by its thread: {Message}", s.JobRunId, message);
            return End(s, JobRunStatus.Failed, message);
        }
        return Sleep(ctx, job, s);
    }

    private static async Task<string> RenderAsync(TaskContext<JobRunState> ctx, Job job, JobRun jobRun, CancellationToken ct)
    {
        var s = ctx.State;
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var jobs = ctx.Services.GetRequiredService<IJobStore>();
        var zone = CronSchedule.WorkspaceZone((await store.GetWorkspaceAsync(ct))?.Settings.TimeZone, ctx.Time);
        var previous = await jobs.GetPreviousRunAsync(job.Id, s.JobRunId, ct);
        var input = JobInput.From(jobRun.Input);
        var context = new JobTemplateContext
        {
            // The attempt's start, so a rerun renders the same prompt.
            Now = TimeZoneInfo.ConvertTime(s.AttemptStartedAt ?? ctx.Time.GetUtcNow(), zone),
            JobName = job.Name,
            TriggerKind = jobRun.TriggerKind.Name(),
            Missed = input.Missed,
            LastRunAt = previous?.CompletedAt is { } at ? TimeZoneInfo.ConvertTime(at, zone) : null,
            LastRunStatus = previous?.Status.ToString().ToLowerInvariant(),
            Variables = input.Variables ?? [],
            Payload = input.Payload,
            HasPayload = input.HasPayload,
        };
        return JobTemplate.Render(job.PromptTemplate, context).Text;
    }

    private static PhaseOutcome<JobRunState> Sleep(TaskContext<JobRunState> ctx, Job job, JobRunState s)
    {
        var deadline = Deadline(s, job, ctx.Time);
        var runKey = s.RunId!.Value.ToString();
        return PhaseOutcome<JobRunState>.Sleep("wait", s, deadline, new SignalWait(BuiltinSignals.Child, runKey), QueuedRuns.RunEnded.Wait(runKey));
    }

    private static DateTimeOffset Deadline(JobRunState s, Job job, TimeProvider time) =>
        (s.AttemptStartedAt ?? time.GetUtcNow()) + TimeSpan.FromMinutes(Math.Max(1, job.TimeoutMinutes));

    // ---------- wait ----------

    private async Task<PhaseOutcome<JobRunState>> WaitAsync(TaskContext<JobRunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var jobs = ctx.Services.GetRequiredService<IJobStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var job = await jobs.GetJobAsync(s.JobId, ct);
        if (job is null || s.RunId is not { } runId)
        {
            return End(s, JobRunStatus.Failed, "The job no longer exists.");
        }
        var run = await jobs.GetRunAsync(runId, ct);
        var task = await storage.GetTaskAsync(runId, ct);
        RunStatus? ended = run?.Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled or RunStatus.Interrupted ? run.Status : null;
        if (ended is null && task is { } t && t.Status.IsTerminal())
        {
            // The task ended without a run row (it should not happen): count it as a failed attempt.
            ended = t.Status == DurableTaskStatus.Cancelled ? RunStatus.Cancelled : RunStatus.Failed;
        }
        if (ended is null && task is null && ctx.ReadSignal(QueuedRuns.RunEnded, runId.ToString()) is not null)
        {
            ended = RunStatus.Cancelled;
        }

        var now = ctx.Time.GetUtcNow();
        switch (ended)
        {
            case RunStatus.Completed:
                return End(s, JobRunStatus.Succeeded, null);
            case RunStatus.Cancelled:
                return End(s, JobRunStatus.Cancelled, "The run was cancelled.");
            case RunStatus.Failed or RunStatus.Interrupted:
                var error = run?.ErrorMessage ?? "The run failed.";
                if (s.Attempt < Math.Max(1, job.MaxAttempts))
                {
                    var retryAt = now + RetryBackoff * s.Attempt;
                    s.Attempt++;
                    s.RunId = null;
                    s.AttemptStartedAt = null;
                    ctx.Tx.Project(new JobRunChanged(s.JobRunId, Attempt: s.Attempt, ErrorMessage: error));
                    log.LogInformation("Job run {JobRunId} retries at {RetryAt} (attempt {Attempt})", s.JobRunId, retryAt, s.Attempt);
                    return PhaseOutcome<JobRunState>.Sleep("submit", s, retryAt);
                }
                return End(s, JobRunStatus.Failed, error);
        }

        if (now < Deadline(s, job, ctx.Time))
        {
            return Sleep(ctx, job, s);
        }

        // Timed out: cancel the run (a child task, or still queued in its thread), then fail (spec 16 §6.4). A run that was
        // queued when its task was read above may have left the queue since: the commit that takes it off the queue starts
        // its task, so a run no longer in the queue is cancelled as a task.
        var harness = ctx.Services.GetRequiredService<DurableHarness>();
        var message = string.Create(CultureInfo.InvariantCulture, $"The job run timed out after {job.TimeoutMinutes} minute(s).");
        var takenOffQueue = task is null && s.ThreadId is { } threadId
            && await QueuedRuns.CancelAsync(harness, storage, ctx.Time, threadId, runId, job.AgentId, ct);
        if (!takenOffQueue)
        {
            await harness.CancelTaskAsync(runId, message, ct);
        }
        log.LogInformation("Job run {JobRunId} timed out", s.JobRunId);
        return End(s, JobRunStatus.Failed, message);
    }

    // ---------- finish ----------

    private async Task<PhaseOutcome<JobRunState>> FinishAsync(TaskContext<JobRunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (!s.Finalized)
        {
            var storage = ctx.Services.GetRequiredService<IDurableStorage>();
            for (var attempt = 1; ; attempt++)
            {
                var doc = await storage.GetStateDocAsync(s.JobId, JobDocs.Slots, ct);
                var (slots, start) = await ReleaseAsync(ctx, JobSlotsDoc.Read(doc), ct);
                var end = await EndChangesAsync(ctx, ct);
                s.Finalized = true;
                try
                {
                    await ctx.CommitNowAsync(tx =>
                    {
                        tx.SetStateDoc(s.JobId, JobDocs.Slots, slots, doc?.Version ?? 0);
                        foreach (var id in start)
                        {
                            tx.StartTask(this, NewState(s.JobId, id), StartOptions(id));
                        }
                        end(tx);
                    }, s, ct);
                    break;
                }
                catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < CommitAttempts)
                {
                    // A trigger changed the job's slots at the same moment: read them again.
                    s.Finalized = false;
                }
            }
        }
        return PhaseOutcome<JobRunState>.Complete(s, System.Text.Json.JsonSerializer.SerializeToNode(new { status = s.Outcome }, ctx.Json));
    }

    /// <summary>The job's slots without this job run, and the waiting job runs to start now (D28).</summary>
    private static async Task<(JobSlotsDoc Slots, List<Guid> Start)> ReleaseAsync(TaskContext<JobRunState> ctx, JobSlotsDoc slots, CancellationToken ct)
    {
        var s = ctx.State;
        var jobs = ctx.Services.GetRequiredService<IJobStore>();
        slots.Running.RemoveAll(id => id == s.JobRunId);
        slots.Waiting.RemoveAll(id => id == s.JobRunId);
        var start = new List<Guid>();
        while (slots.Waiting.Count > 0 && slots.Running.Count == 0)
        {
            var next = slots.Waiting[0];
            slots.Waiting.RemoveAt(0);
            if (await jobs.GetJobRunAsync(next, ct) is { Status: JobRunStatus.Queued })
            {
                slots.Running.Add(next);
                start.Add(next);
            }
        }
        return (slots, start);
    }

    /// <summary>The job run's end: its row, the <c>job.run</c> event and, when it failed, a <c>JobFailed</c> notification.</summary>
    private static async Task<Action<CommitBuilder>> EndChangesAsync(TaskContext<JobRunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var job = await ctx.Services.GetRequiredService<IJobStore>().GetJobAsync(s.JobId, ct);
        var agent = (s.AgentId ?? job?.AgentId) is { } ownerId
            ? await ctx.Services.GetRequiredService<IRuntimeStore>().GetAgentAsync(ownerId, ct)
            : null;
        var now = ctx.Time.GetUtcNow();
        var status = s.Outcome ?? JobRunStatus.Failed;
        var error = s.ErrorMessage;
        return tx =>
        {
            tx.Project(new JobRunChanged(s.JobRunId, status, CompletedAt: now, ErrorMessage: error));
            JobEvents.EmitJobRun(tx, s.JobId, s.JobRunId, status);
            if (status == JobRunStatus.Failed)
            {
                var route = s.ThreadId is { } threadId && (s.AgentId ?? job?.AgentId) is { } agentId
                    ? $"/agents/{agentId}/threads/{threadId}"
                    : $"/jobs/{s.JobId}";
                // The title names the agent (spec 23 §6.8).
                var title = agent is null ? $"Job \"{job?.Name ?? "?"}\" failed" : $"{agent.Name}'s job \"{job?.Name ?? "?"}\" failed";
                NotificationCommits.Request(tx, NotificationKind.JobFailed, title, error ?? "The job run failed.", route, now);
            }
        };
    }

    // ---------- cancel / unexpected failure ----------

    public override async ValueTask OnAbortAsync(TaskContext<JobRunState> ctx, AbortReason reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var s = ctx.State;
        if (s.Finalized)
        {
            return;
        }
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        // A run with a task is a child: the harness cancels it with this task. A queued one is taken off its thread's queue.
        if (reason == AbortReason.Cancelled && s.RunId is { } runId && s.ThreadId is { } threadId && s.AgentId is { } agentId
            && await storage.GetTaskAsync(runId, ct) is null)
        {
            await QueuedRuns.CancelAsync(ctx.Services.GetRequiredService<DurableHarness>(), storage, ctx.Time, threadId, runId, agentId, ct);
        }
        if (reason == AbortReason.Cancelled)
        {
            s.Outcome = JobRunStatus.Cancelled;
            s.ErrorMessage ??= "Cancelled.";
        }
        else
        {
            s.Outcome = JobRunStatus.Failed;
            s.ErrorMessage = "The job run stopped because of an internal error in otomo.";
        }
        // The abort commit cannot be retried, so the slots are written without a version; triggers prune stale entries (D28).
        var doc = await storage.GetStateDocAsync(s.JobId, JobDocs.Slots, ct);
        var (slots, start) = await ReleaseAsync(ctx, JobSlotsDoc.Read(doc), ct);
        ctx.Tx.SetStateDoc(s.JobId, JobDocs.Slots, slots);
        foreach (var id in start)
        {
            ctx.Tx.StartTask(this, NewState(s.JobId, id), StartOptions(id));
        }
        (await EndChangesAsync(ctx, ct))(ctx.Tx);
        s.Finalized = true;
    }

    private static PhaseOutcome<JobRunState> End(JobRunState s, JobRunStatus status, string? error)
    {
        s.Outcome = status;
        s.ErrorMessage = error;
        return PhaseOutcome<JobRunState>.Next("finish", s);
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
