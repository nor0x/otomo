using System.Text.Json;
using System.Text.Json.Nodes;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;

namespace Otomo.Runtime.Jobs;

/// <summary>Starts job runs (spec 16 §5, §6.3). Scoped; workspace-filtered.</summary>
public interface IJobService
{
    /// <summary>
    /// Records a job run for one occurrence and starts it, queues it or skips it (spec 16 §6.3). The same occurrence key
    /// returns the job run it created before.
    /// </summary>
    Task<JobRun> TriggerAsync(Guid jobId, JobTriggerKind kind, string occurrenceKey, JsonObject input, CancellationToken ct);

    /// <summary>Like <see cref="TriggerAsync(Guid, JobTriggerKind, string, JsonObject, CancellationToken)"/>, with the trigger that fired.</summary>
    Task<JobRun> TriggerAsync(JobOccurrence occurrence, CancellationToken ct);

    /// <summary>Cancels a queued or running job run and its run.</summary>
    Task<JobRun> CancelAsync(Guid jobId, Guid jobRunId, CancellationToken ct);
}

public sealed record JobOccurrence(Guid JobId, JobTriggerKind Kind, string OccurrenceKey, JsonObject? Input = null, Guid? TriggerId = null);

/// <summary>
/// Reads of jobs for the runtime, implemented by the server on <c>OtomoDbContext</c>. Scoped; jobs are workspace-filtered,
/// and triggers, job runs and runs are only found through a job of the workspace (D29).
/// </summary>
public interface IJobStore
{
    Task<Job?> GetJobAsync(Guid jobId, CancellationToken ct);

    Task<JobTrigger?> GetTriggerAsync(Guid triggerId, CancellationToken ct);

    Task<JobRun?> GetJobRunAsync(Guid jobRunId, CancellationToken ct);

    Task<JobRun?> FindJobRunAsync(Guid jobId, string occurrenceKey, CancellationToken ct);

    /// <summary>The latest job run of the job that ended (succeeded, failed or cancelled) before this one was created.</summary>
    Task<JobRun?> GetPreviousRunAsync(Guid jobId, Guid jobRunId, CancellationToken ct);

    Task<Run?> GetRunAsync(Guid runId, CancellationToken ct);
}

/// <summary>State docs of a job (scope: the job's ID).</summary>
public static class JobDocs
{
    /// <summary><see cref="JobSlotsDoc"/>.</summary>
    public const string Slots = "job.slots";
}

/// <summary>
/// The job's active job runs (they have an <c>otomo.job.run</c> task) and the ones queued behind them by the <c>Queue</c>
/// policy (no task yet), oldest first (D28). Written with its version, so triggers and ending runs serialize.
/// </summary>
public sealed record JobSlotsDoc(List<Guid> Running, List<Guid> Waiting)
{
    public static JobSlotsDoc Read(StateDocRecord? doc) =>
        doc is null ? new([], []) : doc.Value.Deserialize<JobSlotsDoc>(DurableJson.Options) is { } slots
            ? new([.. slots.Running ?? []], [.. slots.Waiting ?? []])
            : new([], []);
}

/// <summary>Error codes of jobs.</summary>
public static class JobErrors
{
    public const string JobNotFound = "job_not_found";
    public const string JobRunNotFound = "job_run_not_found";
    public const string JobRunEnded = "job_run_ended";
    public const string InvalidOccurrenceKey = "invalid_occurrence_key";
}

/// <summary>What a job run was triggered with, stored in <c>JobRun.Input</c>.</summary>
public sealed record JobInput
{
    /// <summary>Run variables of a manual run.</summary>
    public Dictionary<string, string>? Variables { get; init; }

    /// <summary>The webhook body; a text body is a JSON string.</summary>
    public JsonNode? Payload { get; init; }

    public bool HasPayload { get; init; }

    /// <summary>A cron occurrence that fired late (spec 16 §6.1).</summary>
    public bool Missed { get; init; }

    public JsonObject ToJson() => (JsonObject)JsonSerializer.SerializeToNode(this, OtomoJson.Options)!;

    public static JobInput From(JsonObject? input) =>
        input is null ? new JobInput() : input.Deserialize<JobInput>(OtomoJson.Options) ?? new JobInput();

    public static JobInput From(JsonElement? input) =>
        input is { ValueKind: JsonValueKind.Object } element ? element.Deserialize<JobInput>(OtomoJson.Options) ?? new JobInput() : new JobInput();
}

/// <summary>Payload of <c>job.run</c> on the <c>workspace</c> topic (spec 03 §5.7).</summary>
public sealed record JobRunEventData(Guid JobId, Guid JobRunId, JobRunStatus Status);

public static class JobEvents
{
    public const string JobRun = "job.run";

    public static void EmitJobRun(CommitBuilder tx, Guid jobId, Guid jobRunId, JobRunStatus status)
    {
        ArgumentNullException.ThrowIfNull(tx);
        tx.Emit(RuntimeTopics.Workspace, JobRun, new JobRunEventData(jobId, jobRunId, status));
    }
}

/// <summary>A job run was recorded (spec 16 §6.3). <paramref name="ErrorMessage"/> says why a skipped run was skipped.</summary>
public sealed record JobRunCreated(
    Guid JobRunId, Guid JobId, Guid? TriggerId, JobTriggerKind TriggerKind, string OccurrenceKey, JobRunStatus Status, JsonObject? Input,
    DateTimeOffset At, string? ErrorMessage = null);

/// <summary>Changes the given fields of a job run; null leaves a field as it is.</summary>
public sealed record JobRunChanged(
    Guid JobRunId, JobRunStatus? Status = null, int? Attempt = null, Guid? ThreadId = null, Guid? RunId = null,
    DateTimeOffset? StartedAt = null, DateTimeOffset? CompletedAt = null, string? ErrorMessage = null);

/// <summary>A cron trigger's next occurrence and the task that waits for it (null: not scheduled).</summary>
public sealed record JobTriggerScheduled(Guid TriggerId, DateTimeOffset? NextFireAt, Guid? DurableTaskId);

/// <summary>A cron trigger fired.</summary>
public sealed record JobTriggerFired(Guid TriggerId, DateTimeOffset FiredAt, DateTimeOffset? NextFireAt);

public static class JobStatuses
{
    public static bool IsTerminal(this JobRunStatus status) =>
        status is JobRunStatus.Succeeded or JobRunStatus.Failed or JobRunStatus.Skipped or JobRunStatus.Cancelled;

    /// <summary>Why a job's occurrences are skipped right now, or null.</summary>
    public static string? SkipReason(Job job, Agent? agent)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.ArchivedAt is not null ? "The job is archived."
            : !job.Enabled ? "The job is disabled."
            : agent is null || !agent.Enabled || agent.ArchivedAt is not null ? "The job's agent is disabled or archived."
            : null;
    }

    /// <summary><c>{{trigger.kind}}</c>: <c>cron</c>, <c>webhook</c> or <c>manual</c>.</summary>
    public static string Name(this JobTriggerKind kind) => kind switch
    {
        JobTriggerKind.Cron => "cron",
        JobTriggerKind.Webhook => "webhook",
        _ => "manual",
    };
}
