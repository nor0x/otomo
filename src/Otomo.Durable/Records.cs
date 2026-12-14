using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.Durable;

// Persisted records of the durable harness (spec 07 §4). Storages return copies; changing them changes nothing.

public enum EntryState
{
    Sealed,
    Streaming,
}

public enum DurableTaskStatus
{
    Pending,
    Running,
    Sleeping,
    Completed,
    Failed,
    Cancelled,
}

public enum SubmissionStatus
{
    Accepted,
    Processing,
    Done,
    Rejected,
}

public enum SignalResult
{
    Delivered,
    Duplicate,
    Invalid,
    Closed,
    NotFound,
}

public enum CancelResult
{
    Requested,
    AlreadyTerminal,
    NotFound,
}

public enum AbortReason
{
    Cancelled,
    Failed,
}

public static class DurableTaskStatusExtensions
{
    public static bool IsTerminal(this DurableTaskStatus status) =>
        status is DurableTaskStatus.Completed or DurableTaskStatus.Failed or DurableTaskStatus.Cancelled;
}

public sealed record ConversationRecord(Guid Id, long NextSeq, JsonObject? Metadata, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt);

/// <summary>One transcript entry. <see cref="TaskId"/> is the task that appended it; only that task may update it while streaming.</summary>
public sealed record EntryRecord(
    Guid ConversationId,
    long Seq,
    Guid Id,
    string Type,
    JsonNode Payload,
    Guid? RunId,
    EntryState State,
    Guid? TaskId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record StateDocRecord(Guid ScopeId, string Name, long Version, JsonNode Value, DateTimeOffset UpdatedAt);

/// <summary>What a sleeping task waits for: any of the signals, or all of them when <see cref="All"/> (children).</summary>
public sealed record TaskWaits(IReadOnlyList<SignalWait> Signals, bool All = false);

/// <summary>A task's error. <see cref="Attempts"/> counts failed attempts of the current phase (spec 07 §6.5).</summary>
public sealed record TaskError(string Code, string Message, int Attempts = 0);

public sealed record TaskRecord
{
    public required Guid Id { get; init; }
    public required string Kind { get; init; }
    public int KindVersion { get; init; } = 1;
    public Guid? ConversationId { get; init; }
    public Guid? ParentTaskId { get; init; }
    public DurableTaskStatus Status { get; init; }
    public required string Phase { get; init; }
    public required JsonNode State { get; init; }
    public int RestartCount { get; init; }

    /// <summary>The phase-started marker: how many times the current phase was claimed. Above 1 means a rerun.</summary>
    public int PhaseAttempt { get; init; }

    public DateTimeOffset? WakeAt { get; init; }
    public TaskWaits? Waits { get; init; }
    public bool CancelRequested { get; init; }
    public string? CancelReason { get; init; }
    public string? LeaseOwner { get; init; }
    public DateTimeOffset? LeaseExpiresAt { get; init; }
    public int Priority { get; init; } = 100;
    public JsonNode? Result { get; init; }
    public TaskError? Error { get; init; }
    public long RowVersion { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed record SignalRecord(Guid Id, Guid TaskId, string Name, string Key, JsonNode? Value, DateTimeOffset? ConsumedAt, DateTimeOffset CreatedAt)
{
    public T? ValueAs<T>(JsonSerializerOptions? options = null) =>
        Value is null ? default : Value.Deserialize<T>(options ?? DurableJson.Options);
}

public sealed record SubmissionRecord(
    Guid Id,
    Guid ConversationId,
    string RequestId,
    string Type,
    JsonObject Payload,
    SubmissionStatus Status,
    Guid? TaskId,
    JsonObject? Result,
    DateTimeOffset CreatedAt);

public sealed record MemoRecord(Guid TaskId, string Key, JsonNode Value, DateTimeOffset CreatedAt);

public sealed record OutboxRecord(long Id, string Topic, string Type, JsonNode Data, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);

public sealed record ChildTaskResult(Guid TaskId, DurableTaskStatus Status, JsonNode? Result, TaskError? Error);

/// <summary>A task as callers see it (no lease internals).</summary>
public sealed record TaskSnapshot(
    Guid Id,
    string Kind,
    int KindVersion,
    Guid? ConversationId,
    Guid? ParentTaskId,
    DurableTaskStatus Status,
    string Phase,
    JsonNode State,
    int RestartCount,
    DateTimeOffset? WakeAt,
    TaskWaits? Waits,
    bool CancelRequested,
    int Priority,
    JsonNode? Result,
    TaskError? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt)
{
    public static TaskSnapshot From(TaskRecord t) => new(
        t.Id, t.Kind, t.KindVersion, t.ConversationId, t.ParentTaskId, t.Status, t.Phase, t.State.DeepClone(), t.RestartCount,
        t.WakeAt, t.Waits, t.CancelRequested, t.Priority, t.Result?.DeepClone(), t.Error, t.CreatedAt, t.UpdatedAt, t.CompletedAt);
}

/// <summary>A task the scheduler claimed, with the signals and child results that woke it.</summary>
public sealed record ClaimedTask(TaskRecord Task, bool Restarted, IReadOnlyList<SignalRecord> WakeSignals, IReadOnlyList<ChildTaskResult> ChildResults);

public sealed record ClaimBatch(IReadOnlyList<ClaimedTask> Tasks)
{
    public static readonly ClaimBatch Empty = new([]);
}

/// <summary>
/// How a task starts. <paramref name="ParentTaskId"/> makes it the child of a task other than the committing one (D26): the
/// parent gets <see cref="BuiltinSignals.Child"/> when it ends and cancelling the parent cancels it.
/// </summary>
public sealed record StartTaskOptions(Guid? TaskId = null, Guid? ConversationId = null, int Priority = 100, Guid? ParentTaskId = null);

public sealed record SubmissionRequest(string RequestId, string Type, JsonObject Payload);

public sealed record SubmitResult(Guid SubmissionId, SubmissionStatus Status, Guid? TaskId, bool Duplicate, JsonObject? Result);

/// <summary>
/// Filter for listing tasks, ordered by <c>(created_at, id)</c>. <see cref="AfterCreatedAt"/> and <see cref="AfterId"/> together
/// are the paging cursor (the last task of the previous page).
/// </summary>
public sealed record TaskQuery(
    bool NonTerminalOnly = false,
    Guid? ConversationId = null,
    Guid? ParentTaskId = null,
    DateTimeOffset? AfterCreatedAt = null,
    Guid? AfterId = null,
    int Limit = 100);

public sealed record CleanupResult(int Memos, int Signals, int OutboxRows);

/// <summary>What <see cref="DurableHarness.GetSchedulerStatsAsync"/> reports.</summary>
public sealed record SchedulerStats(int RunningPhases, int MaxConcurrency, IReadOnlyDictionary<DurableTaskStatus, int> TasksByStatus);
