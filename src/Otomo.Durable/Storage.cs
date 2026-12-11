using System.Text.Json.Nodes;

namespace Otomo.Durable;

/// <summary>
/// Where the harness keeps its state (spec 07 §5.8). Every write is one atomic <see cref="CommitAsync"/>.
/// Implementations must pass <c>DurableStorageConformanceTests</c>.
/// </summary>
public interface IDurableStorage
{
    /// <summary>
    /// Claims up to <paramref name="max"/> runnable tasks for <paramref name="owner"/> (spec 07 §6.1): pending tasks; sleeping
    /// tasks whose timer is due, whose waits are satisfied or that were asked to cancel; running tasks whose lease expired
    /// (their restart count goes up). A claim sets status <c>Running</c>, the lease, and bumps the phase-started marker.
    /// </summary>
    Task<ClaimBatch> ClaimRunnableAsync(string owner, int max, DateTimeOffset now, CancellationToken ct);

    /// <summary>Extends the lease while <paramref name="owner"/> still holds the running task.</summary>
    Task<bool> RenewLeaseAsync(Guid taskId, string owner, DateTimeOffset until, CancellationToken ct);

    /// <summary>Applies all operations atomically, or none. Checks the batch's lease guard and row version.</summary>
    Task<CommitResult> CommitAsync(CommitBatch batch, CancellationToken ct);

    /// <summary>The earliest timer of a sleeping task, if any.</summary>
    Task<DateTimeOffset?> NextWakeAtAsync(CancellationToken ct);

    Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<TaskRecord>> ListTasksAsync(TaskQuery query, CancellationToken ct);
    Task<IReadOnlyDictionary<DurableTaskStatus, int>> CountTasksAsync(CancellationToken ct);
    Task<ConversationRecord?> GetConversationAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct);
    Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct);
    Task<SubmissionRecord?> GetSubmissionAsync(Guid conversationId, string requestId, CancellationToken ct);
    Task<IReadOnlyList<SignalRecord>> GetSignalsAsync(Guid taskId, CancellationToken ct);
    Task<MemoRecord?> GetMemoAsync(Guid taskId, string key, CancellationToken ct);

    /// <summary>Unpublished outbox rows with an ID above <paramref name="afterId"/>, in ID order.</summary>
    Task<IReadOnlyList<OutboxRecord>> ReadOutboxAsync(long afterId, int limit, CancellationToken ct);
    Task MarkPublishedAsync(IReadOnlyList<long> ids, DateTimeOffset publishedAt, CancellationToken ct);

    /// <summary>Retention (spec 07 §6.7).</summary>
    Task<CleanupResult> CleanupAsync(DateTimeOffset terminalBefore, DateTimeOffset outboxPublishedBefore, CancellationToken ct);

    /// <summary>Deletes a conversation with its entries, state docs, submissions and tasks. False if a task of it is still active.</summary>
    Task<bool> DeleteConversationAsync(Guid conversationId, CancellationToken ct);
}

/// <summary>Reads for submission routers and phases.</summary>
public interface IDurableReader
{
    Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<TaskRecord>> ListTasksAsync(TaskQuery query, CancellationToken ct);
    Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct);
    Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct);
}

/// <summary>The task a commit is made for: the commit is rejected unless <see cref="Owner"/> still holds it at <see cref="RowVersion"/>.</summary>
public sealed record TaskGuard(Guid TaskId, string Owner, long RowVersion);

public sealed record CommitBatch(TaskGuard? Guard, IReadOnlyList<CommitOp> Ops)
{
    public bool Has<T>() where T : CommitOp => Ops.Any(o => o is T);
}

public abstract record CommitOp;

/// <summary>Creates the conversation; does nothing if it exists.</summary>
public sealed record CreateConversationOp(Guid ConversationId, JsonObject? Metadata) : CommitOp;

public sealed record AppendEntryOp(Guid ConversationId, Guid EntryId, string Type, JsonNode Payload, Guid? RunId, bool Streaming) : CommitOp;

public sealed record UpdateStreamingEntryOp(Guid ConversationId, long Seq, JsonNode Payload, bool Seal) : CommitOp;

public sealed record SetStateDocOp(Guid ScopeId, string Name, JsonNode Value, long? ExpectedVersion) : CommitOp;

public sealed record DeleteStateDocOp(Guid ScopeId, string Name) : CommitOp;

public sealed record InsertTaskOp(TaskRecord Task) : CommitOp;

/// <summary>Changes the guard's task. Bumps its row version.</summary>
public sealed record UpdateTaskOp(TaskUpdate Update) : CommitOp;

/// <summary>
/// Inserts a signal. With <see cref="Strict"/> a missing task, a terminal task or a duplicate fails the commit
/// (<c>DurableHarness.SignalAsync</c>); otherwise they are skipped (signals sent from inside commits).
/// </summary>
public sealed record InsertSignalOp(Guid TaskId, string Name, string Key, JsonNode? Value, bool Strict) : CommitOp;

/// <summary>Sets <c>cancel_requested</c> on a task that is not terminal yet.</summary>
public sealed record RequestCancelOp(Guid TaskId, string Reason) : CommitOp;

public sealed record InsertSubmissionOp(SubmissionRecord Submission) : CommitOp;

/// <summary>Stores a memo; an existing value for the key is kept.</summary>
public sealed record SetMemoOp(Guid TaskId, string Key, JsonNode Value) : CommitOp;

/// <summary>
/// An outbox row. With <see cref="Bind"/> the storage builds the data while it applies the commit, so it can contain the
/// sequence numbers of entries appended earlier in the same commit.
/// </summary>
public sealed record EmitOp(string Topic, string Type, JsonNode Data, Func<EntrySeqs, JsonNode>? Bind = null) : CommitOp
{
    public JsonNode DataFor(EntrySeqs seqs) => Bind is null ? Data : Bind(seqs);
}

/// <summary>
/// A domain projection change, passed to the projection handler in the commit's transaction (spec 07 §5.6). With
/// <see cref="Bind"/> the change is built while the commit is applied (see <see cref="EmitOp"/>).
/// </summary>
public sealed record ProjectOp(object Change, Func<EntrySeqs, object>? Bind = null) : CommitOp
{
    public object ChangeFor(EntrySeqs seqs) => Bind is null ? Change : Bind(seqs);
}

/// <summary>The sequence numbers given to the entries appended so far in the commit being applied, by entry ID.</summary>
public sealed class EntrySeqs(IReadOnlyDictionary<Guid, long> seqs)
{
    public long Of(EntryHandle entry) => Of(entry.EntryId);

    public long Of(Guid entryId) =>
        seqs.TryGetValue(entryId, out var seq) ? seq : throw new InvalidOperationException($"Entry {entryId} was not appended earlier in this commit.");
}

/// <summary>
/// The new values of the guard's task. A terminal status sets <c>completed_at</c>, signals the parent
/// (<see cref="BuiltinSignals.Child"/>) and marks the task's open submissions <c>Done</c>.
/// </summary>
public sealed record TaskUpdate
{
    public required DurableTaskStatus Status { get; init; }
    public required string Phase { get; init; }
    public required JsonNode State { get; init; }
    public int? KindVersion { get; init; }
    public DateTimeOffset? WakeAt { get; init; }
    public TaskWaits? Waits { get; init; }
    public JsonNode? Result { get; init; }
    public TaskError? Error { get; init; }

    /// <summary>Keep the lease (the worker continues); otherwise the lease is cleared.</summary>
    public bool KeepLease { get; init; }

    /// <summary>New phase-started marker; null keeps it.</summary>
    public int? PhaseAttempt { get; init; }

    /// <summary>Signals marked consumed.</summary>
    public IReadOnlyList<Guid> ConsumeSignals { get; init; } = [];
}

public enum CommitFailure
{
    None,
    LeaseLost,
    TaskNotFound,
    TaskClosed,
    DuplicateSignal,
    DuplicateSubmission,
    DuplicateTask,
    ConversationNotFound,
    EntryNotWritable,
    StateDocConflict,
}

/// <summary>The outcome of a commit; <see cref="Seqs"/> are the sequence numbers given to appended entries, in order.</summary>
public sealed record CommitResult(CommitFailure Failure, IReadOnlyList<long> Seqs)
{
    public bool Succeeded => Failure == CommitFailure.None;

    public static CommitResult Ok(IReadOnlyList<long> seqs) => new(CommitFailure.None, seqs);

    public static CommitResult Fail(CommitFailure failure) => new(failure, []);
}

/// <summary>A commit was rejected. <see cref="Failure"/> says why.</summary>
public sealed class DurableCommitException(CommitFailure failure)
    : InvalidOperationException($"The durable commit was rejected: {failure}.")
{
    public CommitFailure Failure { get; } = failure;
}
