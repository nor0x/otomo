using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.Durable;

/// <summary>What a phase sees and can do (spec 07 §5.4).</summary>
public sealed class TaskContext<TState> where TState : class
{
    private readonly TaskExecution _exec;

    internal TaskContext(
        TaskExecution exec,
        string phase,
        TState state,
        bool isRerun,
        int restartCount,
        IReadOnlyList<SignalRecord> wakeSignals,
        IReadOnlyList<ChildTaskResult> childResults,
        IServiceProvider services)
    {
        _exec = exec;
        Phase = phase;
        State = state;
        IsRerun = isRerun;
        RestartCount = restartCount;
        WakeSignals = wakeSignals;
        ChildResults = childResults;
        Services = services;
        Tx = exec.NewBuilder();
    }

    public Guid TaskId => _exec.TaskId;

    public Guid? ConversationId => _exec.ConversationId;

    public Guid? ParentTaskId => _exec.ParentTaskId;

    public string Phase { get; }

    /// <summary>The state of the last checkpoint (or of the last <see cref="CommitNowAsync"/> with a new state).</summary>
    public TState State { get; private set; }

    public int RestartCount { get; }

    /// <summary>True if this phase already started before and did not finish (crash, lease loss, error).</summary>
    public bool IsRerun { get; }

    /// <summary>Signals that woke this phase; consumed by the phase's final commit.</summary>
    public IReadOnlyList<SignalRecord> WakeSignals { get; }

    public IReadOnlyList<ChildTaskResult> ChildResults { get; }

    /// <summary>Buffered changes, committed together with the phase outcome.</summary>
    public CommitBuilder Tx { get; }

    /// <summary>Scoped to this phase execution.</summary>
    public IServiceProvider Services { get; }

    public TimeProvider Time => _exec.Time;

    public JsonSerializerOptions Json => _exec.Json;

    /// <summary>The value of the first wake signal with this definition's name (and key, if given).</summary>
    public T? ReadSignal<T>(SignalDefinition<T> signal, string? key = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var record = WakeSignals.FirstOrDefault(s => s.Name == signal.Name && (key is null || s.Key == key));
        return record is null ? default : record.ValueAs<T>(Json);
    }

    /// <summary>
    /// Commits now, before the phase ends: use it for an intent before a side effect that must not repeat
    /// (phase contract rule 2). With <paramref name="newState"/> the task's state is checkpointed too.
    /// </summary>
    public async Task CommitNowAsync(Action<CommitBuilder> build, TState? newState = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        var builder = _exec.NewBuilder();
        build(builder);
        JsonNode? stateNode = null;
        if (newState is not null)
        {
            stateNode = DurableJson.ToRequiredNode(newState, Json);
            builder.Add(new UpdateTaskOp(new TaskUpdate
            {
                Status = DurableTaskStatus.Running,
                Phase = Phase,
                State = stateNode,
                KindVersion = _exec.KindVersion,
                KeepLease = true,
            }));
        }
        await _exec.CommitAsync(builder, ct);
        if (newState is not null)
        {
            State = newState;
            _exec.CommittedState = stateNode!;
        }
    }

    /// <summary>
    /// Runs <paramref name="compute"/> once per task and key: the result is committed, and a rerun gets the stored value
    /// instead of calling it again (phase contract rule 4).
    /// </summary>
    public async Task<T> MemoAsync<T>(string key, Func<CancellationToken, Task<T>> compute, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(compute);
        var existing = await _exec.Storage.GetMemoAsync(TaskId, key, ct);
        if (existing is not null)
        {
            return Unwrap<T>(existing.Value);
        }
        var value = await compute(ct);
        var builder = _exec.NewBuilder();
        // Wrapped, so a null result is a stored value too.
        builder.Add(new SetMemoOp(TaskId, key, new JsonObject { ["v"] = DurableJson.ToNode(value, Json) }));
        await _exec.CommitAsync(builder, ct);
        var stored = await _exec.Storage.GetMemoAsync(TaskId, key, ct);
        return stored is null ? value : Unwrap<T>(stored.Value);
    }

    private T Unwrap<T>(JsonNode memo) => DurableJson.FromNode<T>(memo["v"], Json);

    /// <summary>Appends a streaming entry to the task's conversation now and returns its writer (spec 07 §5.5).</summary>
    public Task<StreamingEntryWriter> BeginStreamingEntryAsync(string type, JsonNode initialPayload, Guid? runId, CancellationToken ct) =>
        BeginStreamingEntryAsync(type, initialPayload, runId, also: null, ct);

    /// <summary>
    /// Appends a streaming entry now, together with the changes <paramref name="also"/> adds to the same commit (e.g. an
    /// event announcing the entry), and returns its writer.
    /// </summary>
    public async Task<StreamingEntryWriter> BeginStreamingEntryAsync(
        string type, JsonNode initialPayload, Guid? runId, Action<CommitBuilder, EntryHandle>? also, CancellationToken ct)
    {
        var conversationId = ConversationId ?? throw new InvalidOperationException("The task has no conversation.");
        var builder = _exec.NewBuilder();
        var handle = builder.AppendEntry(conversationId, type, initialPayload, runId, streaming: true);
        also?.Invoke(builder, handle);
        await _exec.CommitAsync(builder, ct);
        return new StreamingEntryWriter(_exec, conversationId, handle.Seq());
    }
}

/// <summary>One worker's hold on a claimed task: the lease guard, its row version, and commit plumbing.</summary>
internal sealed class TaskExecution
{
    private long _rowVersion;

    public TaskExecution(DurableHarness harness, TaskRecord task, CancellationTokenSource leaseLost)
    {
        Harness = harness;
        TaskId = task.Id;
        ConversationId = task.ConversationId;
        ParentTaskId = task.ParentTaskId;
        KindVersion = task.KindVersion;
        CommittedState = task.State;
        Waits = task.Waits;
        LeaseLost = leaseLost;
        _rowVersion = task.RowVersion;
    }

    public DurableHarness Harness { get; }
    public Guid TaskId { get; }
    public Guid? ConversationId { get; }
    public Guid? ParentTaskId { get; }
    public int KindVersion { get; set; }

    /// <summary>The waits the task was claimed with; kept on a retry or release so the rerun sees the same wake signals.</summary>
    public TaskWaits? Waits { get; set; }

    /// <summary>The state of the last committed checkpoint; kept when a failed phase is retried.</summary>
    public JsonNode CommittedState { get; set; }

    public CancellationTokenSource LeaseLost { get; }

    public IDurableStorage Storage => Harness.Storage;
    public TimeProvider Time => Harness.Time;
    public JsonSerializerOptions Json => Harness.Options.Json;
    public long RowVersion => Interlocked.Read(ref _rowVersion);

    public TaskGuard Guard => new(TaskId, Harness.Owner, RowVersion);

    public CommitBuilder NewBuilder() => new(Json, Time, TaskId);

    /// <summary>Commits for this task. Throws <see cref="DurableCommitException"/> when the storage rejects it.</summary>
    public async Task CommitAsync(CommitBuilder builder, CancellationToken ct)
    {
        var result = await TryCommitAsync(builder, ct);
        if (!result.Succeeded)
        {
            throw new DurableCommitException(result.Failure);
        }
    }

    public async Task<CommitResult> TryCommitAsync(CommitBuilder builder, CancellationToken ct)
    {
        var batch = new CommitBatch(Guard, builder.Ops);
        var result = await Harness.CommitBatchAsync(batch, ct);
        if (result.Succeeded)
        {
            if (batch.Has<UpdateTaskOp>())
            {
                Interlocked.Increment(ref _rowVersion);
            }
            builder.Completed(result.Seqs);
        }
        else if (result.Failure is CommitFailure.LeaseLost or CommitFailure.TaskNotFound)
        {
            await LeaseLost.CancelAsync();
        }
        return result;
    }
}
