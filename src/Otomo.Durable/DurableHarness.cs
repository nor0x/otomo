using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Otomo.Durable;

/// <summary>
/// The durable execution engine (spec 07): one storage plus a scheduler. Every state change is an atomic commit,
/// and events and notifications happen only after it succeeded.
/// </summary>
public sealed class DurableHarness : IAsyncDisposable
{
    private readonly TaskRegistry _registry;
    private readonly IReadOnlyList<IOutboxListener> _outboxListeners;
    private readonly ConcurrentDictionary<Guid, Worker> _running = new();
    private readonly SemaphoreSlim[] _conversationLocks = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];
    private readonly Lock _lifecycle = new();
    private TaskCompletionSource _wake = NewWake();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private Task? _cleanupLoop;
    private Task? _stopping;
    private volatile Exception? _fault;
    private volatile bool _crashed;
    private Dictionary<DurableTaskStatus, int> _counts = [];
    private long _countsRefreshedAt;

    public DurableHarness(
        IDurableStorage storage,
        TaskRegistry registry,
        DurableHarnessOptions options,
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger<DurableHarness> log,
        IEnumerable<IOutboxListener>? outboxListeners = null,
        IEphemeralSink? sink = null,
        IDurableFaultInjector? faults = null)
    {
        Storage = storage;
        _registry = registry;
        Options = options;
        Scopes = scopes;
        Time = time;
        Log = log;
        _outboxListeners = [.. outboxListeners ?? []];
        Sink = sink ?? NullEphemeralSink.Instance;
        Faults = faults ?? NoFaults.Instance;
        Owner = string.IsNullOrEmpty(options.OwnerId)
            ? $"{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}"
            : options.OwnerId;
        if (Owner.Length > 64)
        {
            Owner = Owner[^64..];
        }
        DurableTelemetry.Track(this);
    }

    public string Owner { get; }

    public DurableHarnessOptions Options { get; }

    /// <summary>The storage error that stopped the harness (spec 07 §6.5), if any. <c>/health/ready</c> reports it.</summary>
    public Exception? Fault => _fault;

    public bool IsRunning => _loop is { IsCompleted: false };

    internal IDurableStorage Storage { get; }
    internal IServiceScopeFactory Scopes { get; }
    internal TimeProvider Time { get; }
    internal ILogger Log { get; }
    internal IEphemeralSink Sink { get; }
    internal IDurableFaultInjector Faults { get; }
    internal int RunningCount => _running.Count;
    internal IReadOnlyDictionary<DurableTaskStatus, int> CachedCounts => _counts;

    /// <summary>Scheduler statistics for diagnostics: phases running in this process, the concurrency limit, and tasks by status (fresh from the storage).</summary>
    public async Task<SchedulerStats> GetSchedulerStatsAsync(CancellationToken ct) =>
        new(RunningCount, Options.MaxConcurrency, await Storage.CountTasksAsync(ct));

    // ---------- Conversations ----------

    public async Task CreateConversationAsync(Guid conversationId, JsonObject? metadata, CancellationToken ct)
    {
        var builder = NewBuilder();
        builder.CreateConversation(conversationId, metadata);
        await CommitAsync(builder, ct);
    }

    public Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct) =>
        Storage.ReadEntriesAsync(conversationId, afterSeq, limit, ct);

    public async Task<T?> ReadStateDocAsync<T>(Guid scopeId, string name, CancellationToken ct)
    {
        var doc = await Storage.GetStateDocAsync(scopeId, name, ct);
        return doc is null ? default : DurableJson.FromNode<T>(doc.Value, Options.Json);
    }

    /// <summary>Deletes a conversation and everything in it; fails if one of its tasks is still active (spec 07 §6.7).</summary>
    public async Task DeleteConversationAsync(Guid conversationId, CancellationToken ct)
    {
        ThrowIfStopped();
        if (!await Storage.DeleteConversationAsync(conversationId, ct))
        {
            throw new InvalidOperationException("The conversation still has active tasks.");
        }
    }

    // ---------- Input ----------

    /// <summary>
    /// Stores a submission and routes it in the same commit (spec 07 §5.2). Idempotent per <c>(conversationId, requestId)</c>:
    /// a repeat returns the stored result with <see cref="SubmitResult.Duplicate"/> set and does nothing else.
    /// </summary>
    public async Task<SubmitResult> SubmitAsync(Guid conversationId, SubmissionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.RequestId);
        ArgumentException.ThrowIfNullOrEmpty(request.Type);
        if (await Storage.GetSubmissionAsync(conversationId, request.RequestId, ct) is { } existing)
        {
            return Duplicate(existing);
        }

        var gate = _conversationLocks[(conversationId.GetHashCode() & int.MaxValue) % _conversationLocks.Length];
        await gate.WaitAsync(ct);
        try
        {
            if (await Storage.GetSubmissionAsync(conversationId, request.RequestId, ct) is { } raced)
            {
                return Duplicate(raced);
            }
            // A task the router attaches to may end before this commit; the strict attach signal then rejects the commit
            // and the submission is routed again (it never waits on a task that is gone).
            for (var attempt = 1; ; attempt++)
            {
                var submission = new SubmissionRecord(
                    Guid.CreateVersion7(Time.GetUtcNow()), conversationId, request.RequestId, request.Type,
                    (JsonObject)request.Payload.DeepClone(), SubmissionStatus.Processing, null, null, Time.GetUtcNow());
                var tx = NewBuilder();
                RouteDecision decision;
                await using (var scope = Scopes.CreateAsyncScope())
                {
                    var router = scope.ServiceProvider.GetService<ISubmissionRouter>()
                        ?? throw new InvalidOperationException("No ISubmissionRouter is registered.");
                    decision = await router.RouteAsync(new SubmissionContext(conversationId, submission, tx, new Reader(Storage)), ct);
                }
                submission = decision switch
                {
                    RouteDecision.StartTask start => submission with { TaskId = start.TaskId, Result = start.Result },
                    RouteDecision.Attached attached => submission with { TaskId = attached.TaskId, Result = attached.Result },
                    RouteDecision.Rejected rejected => submission with
                    {
                        Status = SubmissionStatus.Rejected,
                        Result = new JsonObject { ["code"] = rejected.Code, ["message"] = rejected.Message },
                    },
                    _ => throw new InvalidOperationException("Unknown route decision."),
                };
                var builder = NewBuilder();
                builder.Add(new InsertSubmissionOp(submission));
                if (decision is not RouteDecision.Rejected)
                {
                    builder.AddRange(tx);
                }
                if (decision is RouteDecision.Attached attachedTo)
                {
                    builder.Add(new InsertSignalOp(attachedTo.TaskId, BuiltinSignals.Submission, submission.Id.ToString(), null, Strict: true));
                }
                var result = await CommitBatchAsync(new CommitBatch(null, builder.Ops), ct);
                if (result.Failure == CommitFailure.DuplicateSubmission
                    && await Storage.GetSubmissionAsync(conversationId, request.RequestId, ct) is { } stored)
                {
                    return Duplicate(stored);
                }
                if (result.Failure is CommitFailure.TaskClosed or CommitFailure.TaskNotFound && decision is RouteDecision.Attached && attempt < 5)
                {
                    continue;
                }
                if (!result.Succeeded)
                {
                    throw new DurableCommitException(result.Failure);
                }
                builder.Completed(result.Seqs);
                return new SubmitResult(submission.Id, submission.Status, submission.TaskId, false, submission.Result);
            }
        }
        finally
        {
            gate.Release();
        }

        static SubmitResult Duplicate(SubmissionRecord s) => new(s.Id, s.Status, s.TaskId, true, s.Result);
    }

    // ---------- Tasks ----------

    public async Task<Guid> StartTaskAsync<TState>(TaskDefinition<TState> def, TState state, StartTaskOptions? options, CancellationToken ct)
        where TState : class
    {
        var builder = NewBuilder();
        var id = builder.StartTask(def, state, options);
        await CommitAsync(builder, ct);
        return id;
    }

    public async Task<SignalResult> SignalAsync<T>(Guid taskId, SignalDefinition<T> signal, string key, T value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentException.ThrowIfNullOrEmpty(key);
        if (!signal.IsValid(value))
        {
            return SignalResult.Invalid;
        }
        var op = new InsertSignalOp(taskId, signal.Name, key, DurableJson.ToNode(value, Options.Json), Strict: true);
        var result = await CommitBatchAsync(new CommitBatch(null, [op]), ct);
        return result.Failure switch
        {
            CommitFailure.None => SignalResult.Delivered,
            CommitFailure.TaskNotFound => SignalResult.NotFound,
            CommitFailure.TaskClosed => SignalResult.Closed,
            CommitFailure.DuplicateSignal => SignalResult.Duplicate,
            _ => throw new DurableCommitException(result.Failure),
        };
    }

    /// <summary>
    /// Asks a task and its open descendants to cancel (spec 07 §6.4): a running phase is cancelled in process,
    /// a sleeping task is woken, and the task ends <c>Cancelled</c> after <c>OnAbortAsync</c>.
    /// </summary>
    public async Task<CancelResult> CancelTaskAsync(Guid taskId, string reason, CancellationToken ct)
    {
        var task = await Storage.GetTaskAsync(taskId, ct);
        if (task is null)
        {
            return CancelResult.NotFound;
        }
        if (task.Status.IsTerminal())
        {
            return CancelResult.AlreadyTerminal;
        }
        List<Guid> ids = [taskId, .. await OpenDescendantsAsync(taskId, ct)];
        var builder = NewBuilder();
        foreach (var id in ids)
        {
            builder.Add(new RequestCancelOp(id, reason));
            builder.Add(new InsertSignalOp(id, BuiltinSignals.Cancel, "cancel", new JsonObject { ["reason"] = reason }, Strict: false));
        }
        await CommitAsync(builder, ct);
        return CancelResult.Requested;
    }

    public async Task<TaskSnapshot?> GetTaskAsync(Guid taskId, CancellationToken ct) =>
        await Storage.GetTaskAsync(taskId, ct) is { } task ? TaskSnapshot.From(task) : null;

    public async Task<IReadOnlyList<TaskSnapshot>> ListTasksAsync(TaskQuery query, CancellationToken ct) =>
        [.. (await Storage.ListTasksAsync(query, ct)).Select(TaskSnapshot.From)];

    /// <summary>A commit outside any task, e.g. from an API handler.</summary>
    public async Task CommitAsync(Action<CommitBuilder> build, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(build);
        var builder = NewBuilder();
        build(builder);
        await CommitAsync(builder, ct);
    }

    // ---------- Scheduler ----------

    /// <summary>Starts claiming work. Idempotent.</summary>
    public Task ResumeAsync(CancellationToken ct)
    {
        lock (_lifecycle)
        {
            ThrowIfStopped();
            if (_loop is { IsCompleted: false })
            {
                return Task.CompletedTask;
            }
            _stop = new CancellationTokenSource();
            _stopping = null;
            var token = _stop.Token;
            _loop = Task.Run(() => LoopAsync(token), CancellationToken.None);
            _cleanupLoop = Task.Run(() => CleanupLoopAsync(token), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops claiming, cancels running phases (they give their tasks back) and waits for them to end. Every caller waits
    /// for the same stop: a host stops its services from both <c>StopAsync</c> and the end of <c>RunAsync</c>, and a
    /// second caller that returned early would let the host dispose the storage under a phase still committing.
    /// </summary>
    public Task StopAsync(CancellationToken ct)
    {
        Task? stopping;
        lock (_lifecycle)
        {
            if (_stop is { } stop)
            {
                var loop = _loop;
                var cleanup = _cleanupLoop;
                _loop = null;
                _cleanupLoop = null;
                _stop = null;
                _stopping = Task.Run(() => StopRunningAsync(stop, loop, cleanup), CancellationToken.None);
            }
            stopping = _stopping;
        }
        return stopping is null ? Task.CompletedTask : stopping.WaitAsync(ct);
    }

    private async Task StopRunningAsync(CancellationTokenSource stop, Task? loop, Task? cleanup)
    {
        await stop.CancelAsync();
        var pending = new List<Task>();
        if (loop is not null)
        {
            pending.Add(loop);
        }
        if (cleanup is not null)
        {
            pending.Add(cleanup);
        }
        pending.AddRange(_running.Values.Select(w => w.Completion));
        await Task.WhenAll(pending);
        stop.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(CancellationToken.None);
        DurableTelemetry.Untrack(this);
        foreach (var gate in _conversationLocks)
        {
            gate.Dispose();
        }
    }

    /// <summary>Retention (spec 07 §6.7); the scheduler also runs it every <see cref="DurableHarnessOptions.CleanupInterval"/>.</summary>
    public Task<CleanupResult> RunCleanupAsync(CancellationToken ct)
    {
        var now = Time.GetUtcNow();
        return Storage.CleanupAsync(now - Options.TaskRetention, now - Options.OutboxRetention, ct);
    }

    private async Task LoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested && !_crashed)
        {
            var wake = Volatile.Read(ref _wake).Task;
            try
            {
                var free = Options.MaxConcurrency - _running.Count;
                if (free > 0)
                {
                    var batch = await Storage.ClaimRunnableAsync(Owner, free, Time.GetUtcNow(), stop);
                    foreach (var claim in batch.Tasks)
                    {
                        StartWorker(claim, stop);
                    }
                    if (batch.Tasks.Count > 0)
                    {
                        continue; // there may be more
                    }
                }
                await RefreshCountsAsync(stop);
                var now = Time.GetUtcNow();
                var delay = Options.PollInterval;
                if (await Storage.NextWakeAtAsync(stop) is { } next)
                {
                    var until = next - now;
                    delay = until < TimeSpan.Zero ? TimeSpan.Zero : until < delay ? until : delay;
                }
                if (delay > TimeSpan.Zero)
                {
                    using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    var sleep = Task.Delay(delay, Time, timer.Token);
                    // The timer counts from when it was made: if the clock passed the end of the sleep before that (a
                    // slow query, or a test clock moved from another thread), it would wait for a time already gone.
                    if (Time.GetUtcNow() - now < delay)
                    {
                        await Task.WhenAny(wake, sleep);
                    }
                    await timer.CancelAsync();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !_crashed)
            {
                Log.LogError(ex, "The durable scheduler could not claim tasks; retrying");
                try
                {
                    await Task.Delay(Options.PollInterval, Time, stop);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void StartWorker(ClaimedTask claim, CancellationToken stop)
    {
        var runner = _registry.Find(claim.Task.Kind);
        var worker = new Worker(new CancellationTokenSource(), new CancellationTokenSource());
        _running[claim.Task.Id] = worker;
        // The token sources are not disposed: commits may still cancel them while the worker ends, and they hold no timers.
        if (claim.Restarted)
        {
            DurableTelemetry.Restarts.Add(1, new KeyValuePair<string, object?>("task.kind", claim.Task.Kind));
        }
        _ = Task.Run(async () =>
        {
            using var tokens = new WorkerTokens(worker.Cancel, worker.LeaseLost, stop);
            var lease = runner?.LeaseDuration ?? TimeSpan.FromSeconds(30);
            using var renewal = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var renewer = RenewLeaseAsync(claim.Task.Id, lease, worker.LeaseLost, renewal.Token);
            try
            {
                if (runner is null)
                {
                    var exec = new TaskExecution(this, claim.Task, worker.LeaseLost);
                    await FailUnrunnableAsync(exec, claim.Task, "unknown_task_version", $"No task definition '{claim.Task.Kind}' is registered.");
                }
                else
                {
                    await runner.RunAsync(this, claim, tokens);
                }
            }
            catch (DurableCrashException ex)
            {
                Crash(ex);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.LogError(ex, "Worker for task {TaskId} failed", claim.Task.Id);
            }
            finally
            {
                await renewal.CancelAsync();
                await renewer;
                _running.TryRemove(claim.Task.Id, out _);
                worker.Done.TrySetResult();
                Notify();
            }
        }, CancellationToken.None);
    }

    private async Task RenewLeaseAsync(Guid taskId, TimeSpan lease, CancellationTokenSource leaseLost, CancellationToken ct)
    {
        var every = lease / 3;
        try
        {
            while (true)
            {
                await Task.Delay(every, Time, ct);
                if (_crashed)
                {
                    return;
                }
                if (!await Storage.RenewLeaseAsync(taskId, Owner, Time.GetUtcNow() + lease, ct))
                {
                    Log.LogWarning("Lost the lease of task {TaskId}", taskId);
                    await leaseLost.CancelAsync();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.LogWarning(ex, "Renewing the lease of task {TaskId} failed", taskId);
        }
    }

    private async Task CleanupLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Options.CleanupInterval, Time, stop);
                var result = await RunCleanupAsync(stop);
                Log.LogDebug("Durable cleanup removed {Memos} memos, {Signals} signals, {Outbox} outbox rows", result.Memos, result.Signals, result.OutboxRows);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.LogWarning(ex, "Durable cleanup failed");
            }
        }
    }

    private async Task RefreshCountsAsync(CancellationToken ct)
    {
        var now = Stopwatch.GetTimestamp();
        var last = Interlocked.Read(ref _countsRefreshedAt);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(30))
        {
            return;
        }
        Interlocked.Exchange(ref _countsRefreshedAt, now);
        _counts = new Dictionary<DurableTaskStatus, int>(await Storage.CountTasksAsync(ct));
    }

    /// <summary>Wakes the scheduler loop (new task, signal, finished worker).</summary>
    internal void Notify() => Interlocked.Exchange(ref _wake, NewWake()).TrySetResult();

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---------- Commits ----------

    internal CommitBuilder NewBuilder() => new(Options.Json, Time, currentTaskId: null);

    private async Task CommitAsync(CommitBuilder builder, CancellationToken ct)
    {
        var result = await CommitBatchAsync(new CommitBatch(null, builder.Ops), ct);
        if (!result.Succeeded)
        {
            throw new DurableCommitException(result.Failure);
        }
        builder.Completed(result.Seqs);
    }

    /// <summary>
    /// The one path to the storage. After a successful commit it wakes the scheduler, cancels running phases asked to
    /// cancel, and tells outbox listeners. A storage exception stops the harness (spec 07 §6.5).
    /// </summary>
    internal async Task<CommitResult> CommitBatchAsync(CommitBatch batch, CancellationToken ct)
    {
        ThrowIfStopped();
        await RunFaultAsync(() => Faults.BeforeCommitAsync(batch, ct));
        CommitResult result;
        var started = Stopwatch.GetTimestamp();
        try
        {
            result = await Storage.CommitAsync(batch, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not DurableCrashException)
        {
            SetFault(ex);
            throw;
        }
        finally
        {
            DurableTelemetry.CommitDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        if (!result.Succeeded)
        {
            return result;
        }
        await RunFaultAsync(() => Faults.AfterCommitAsync(batch, ct));

        var wake = false;
        foreach (var op in batch.Ops)
        {
            switch (op)
            {
                case InsertTaskOp or InsertSignalOp:
                    wake = true;
                    break;
                case RequestCancelOp cancel:
                    wake = true;
                    if (_running.TryGetValue(cancel.TaskId, out var worker) && (batch.Guard is null || batch.Guard.TaskId != cancel.TaskId))
                    {
                        await worker.Cancel.CancelAsync();
                    }
                    break;
                case UpdateTaskOp update when update.Update.Status.IsTerminal():
                    wake = true; // a parent may be waiting
                    break;
            }
        }
        if (wake)
        {
            Notify();
        }
        if (batch.Has<EmitOp>())
        {
            foreach (var listener in _outboxListeners)
            {
                try
                {
                    listener.OnOutboxWritten();
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.LogWarning(ex, "An outbox listener failed");
                }
            }
        }
        return result;
    }

    private async Task RunFaultAsync(Func<ValueTask> hook)
    {
        try
        {
            await hook();
        }
        catch (DurableCrashException ex)
        {
            Crash(ex);
            throw;
        }
    }

    internal async Task FailUnrunnableAsync(TaskExecution exec, TaskRecord task, string code, string message)
    {
        Log.LogError("Task {TaskId} ({Kind}) cannot run: {Message}", task.Id, task.Kind, message);
        var builder = exec.NewBuilder();
        builder.Add(new UpdateTaskOp(new TaskUpdate
        {
            Status = DurableTaskStatus.Failed,
            Phase = task.Phase,
            State = task.State,
            Error = new TaskError(code, message),
        }));
        await exec.TryCommitAsync(builder, CancellationToken.None);
    }

    internal async Task<IReadOnlyList<Guid>> OpenDescendantsAsync(Guid taskId, CancellationToken ct)
    {
        var result = new List<Guid>();
        var queue = new Queue<Guid>([taskId]);
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in await Storage.ListTasksAsync(new TaskQuery(NonTerminalOnly: true, ParentTaskId: parent, Limit: 1000), ct))
            {
                result.Add(child.Id);
                queue.Enqueue(child.Id);
            }
        }
        return result;
    }

    private void SetFault(Exception ex)
    {
        if (_fault is not null)
        {
            return;
        }
        _fault = ex;
        Log.LogCritical(ex, "A durable commit failed in the storage; the scheduler stops. Restart the server.");
        _ = Task.Run(() => StopAsync(CancellationToken.None));
    }

    /// <summary>Simulated process death: nothing is written any more.</summary>
    internal void Crash(DurableCrashException ex)
    {
        if (_crashed)
        {
            return;
        }
        _crashed = true;
        Log.LogWarning("Simulated crash: {Message}", ex.Message);
        _stop?.Cancel();
        foreach (var worker in _running.Values)
        {
            worker.LeaseLost.Cancel();
        }
    }

    private void ThrowIfStopped()
    {
        if (_crashed)
        {
            throw new DurableCrashException("The harness crashed.");
        }
    }

    private sealed class Worker(CancellationTokenSource cancel, CancellationTokenSource leaseLost)
    {
        public CancellationTokenSource Cancel { get; } = cancel;
        public CancellationTokenSource LeaseLost { get; } = leaseLost;
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => Done.Task;
    }

    private sealed class Reader(IDurableStorage storage) : IDurableReader
    {
        public Task<TaskRecord?> GetTaskAsync(Guid id, CancellationToken ct) => storage.GetTaskAsync(id, ct);
        public Task<IReadOnlyList<TaskRecord>> ListTasksAsync(TaskQuery query, CancellationToken ct) => storage.ListTasksAsync(query, ct);
        public Task<StateDocRecord?> GetStateDocAsync(Guid scopeId, string name, CancellationToken ct) => storage.GetStateDocAsync(scopeId, name, ct);
        public Task<IReadOnlyList<EntryRecord>> ReadEntriesAsync(Guid conversationId, long afterSeq, int limit, CancellationToken ct) =>
            storage.ReadEntriesAsync(conversationId, afterSeq, limit, ct);
    }

    private sealed class NullEphemeralSink : IEphemeralSink
    {
        public static readonly NullEphemeralSink Instance = new();

        public ValueTask PublishDeltaAsync(Guid conversationId, long seq, object delta, CancellationToken ct) => default;
    }

    private sealed class NoFaults : IDurableFaultInjector
    {
        public static readonly NoFaults Instance = new();

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;
        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) => default;
        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
    }

    internal static ILogger<DurableHarness> NullLog => NullLogger<DurableHarness>.Instance;
}
