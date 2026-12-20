using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Otomo.Durable;

/// <summary>The task definitions the scheduler can run, by kind.</summary>
public sealed class TaskRegistry
{
    private readonly Dictionary<string, ITaskRunner> _runners = new(StringComparer.Ordinal);

    public TaskRegistry()
    {
    }

    public TaskRegistry(IEnumerable<IDurableTaskRegistration> registrations)
    {
        ArgumentNullException.ThrowIfNull(registrations);
        foreach (var registration in registrations)
        {
            registration.AddTo(this);
        }
    }

    public IReadOnlyCollection<string> Kinds => _runners.Keys;

    public TaskRegistry Register<TState>(TaskDefinition<TState> definition) where TState : class
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!_runners.TryAdd(definition.Name, new TaskRunner<TState>(definition)))
        {
            throw new InvalidOperationException($"A task definition named '{definition.Name}' is already registered.");
        }
        return this;
    }

    internal ITaskRunner? Find(string kind) => _runners.GetValueOrDefault(kind);
}

/// <summary>A definition registered in DI with <c>AddDurableTask</c>.</summary>
public interface IDurableTaskRegistration
{
    void AddTo(TaskRegistry registry);
}

internal sealed class DurableTaskRegistration<TState>(TaskDefinition<TState> definition) : IDurableTaskRegistration where TState : class
{
    public void AddTo(TaskRegistry registry) => registry.Register(definition);
}

internal interface ITaskRunner
{
    TimeSpan LeaseDuration { get; }

    Task RunAsync(DurableHarness harness, ClaimedTask claim, WorkerTokens tokens);
}

/// <summary>The cancellation sources of one worker: harness stop, task cancel, lease loss.</summary>
internal sealed class WorkerTokens(CancellationTokenSource cancel, CancellationTokenSource leaseLost, CancellationToken stop) : IDisposable
{
    private readonly CancellationTokenSource _linked = CancellationTokenSource.CreateLinkedTokenSource(stop, cancel.Token, leaseLost.Token);

    public CancellationToken Stop { get; } = stop;
    public CancellationTokenSource Cancel { get; } = cancel;
    public CancellationTokenSource LeaseLost { get; } = leaseLost;
    public CancellationToken Phase => _linked.Token;

    public void Dispose() => _linked.Dispose();
}

/// <summary>Runs the phases of one claimed task and commits each outcome (spec 07 §6.1, §6.4–§6.6).</summary>
internal sealed class TaskRunner<TState>(TaskDefinition<TState> definition) : ITaskRunner where TState : class
{
    public TimeSpan LeaseDuration => definition.LeaseDuration;

    public async Task RunAsync(DurableHarness harness, ClaimedTask claim, WorkerTokens tokens)
    {
        var task = claim.Task;
        var exec = new TaskExecution(harness, task, tokens.LeaseLost);
        var log = harness.Log;

        if (task.KindVersion > definition.Version || (task.KindVersion < definition.Version && definition is not IMigratingTaskDefinition<TState>))
        {
            await harness.FailUnrunnableAsync(exec, task, "unknown_task_version",
                $"Task kind '{task.Kind}' version {task.KindVersion} cannot run on definition version {definition.Version}.");
            return;
        }

        TState state;
        try
        {
            if (task.KindVersion < definition.Version)
            {
                state = ((IMigratingTaskDefinition<TState>)definition).Migrate(task.KindVersion, task.State.DeepClone());
                exec.KindVersion = definition.Version;
                exec.CommittedState = DurableJson.ToRequiredNode(state, exec.Json);
            }
            else
            {
                state = DurableJson.FromNode<TState>(task.State, exec.Json) ?? throw new InvalidOperationException("The task state is null.");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogError(ex, "Task {TaskId} ({Kind}) has a state that cannot be read", task.Id, task.Kind);
            await harness.FailUnrunnableAsync(exec, task, "invalid_state", ex.Message);
            return;
        }

        var phase = task.Phase;
        if (task.CancelRequested)
        {
            await AbortAsync(harness, exec, phase, state, claim.WakeSignals, AbortReason.Cancelled, "cancelled", task.CancelReason ?? "The task was cancelled.");
            return;
        }
        if (task.RestartCount > definition.RestartLimit)
        {
            await AbortAsync(harness, exec, phase, state, claim.WakeSignals, AbortReason.Failed, "restart_limit_exceeded",
                $"The task restarted {task.RestartCount} times after crashes (limit {definition.RestartLimit}).");
            return;
        }

        var wakeSignals = claim.WakeSignals;
        var children = claim.ChildResults;
        var isRerun = task.PhaseAttempt > 1;
        var attempts = task.Error?.Attempts ?? 0;

        while (true)
        {
            if (!definition.Phases.TryGetValue(phase, out var handler))
            {
                await harness.FailUnrunnableAsync(exec, task, "unknown_phase", $"Task kind '{task.Kind}' has no phase '{phase}'.");
                return;
            }

            PhaseOutcome<TState> outcome;
            CommitBuilder tx;
            var started = Stopwatch.GetTimestamp();
            using (var activity = DurableTelemetry.Source.StartActivity("durable.phase"))
            {
                activity?.SetTag("task.kind", task.Kind);
                activity?.SetTag("task.id", task.Id);
                activity?.SetTag("phase", phase);
                activity?.SetTag("rerun", isRerun);
                await using var scope = harness.Scopes.CreateAsyncScope();
                var ctx = new TaskContext<TState>(exec, phase, state, isRerun, task.RestartCount, wakeSignals, children, scope.ServiceProvider);
                tx = ctx.Tx;
                try
                {
                    outcome = await handler(ctx, tokens.Phase);
                    await harness.Faults.MidPhaseAsync(task.Id, phase, tokens.Phase);
                }
                catch (DurableCrashException)
                {
                    throw;
                }
                catch (Exception ex) when (tokens.LeaseLost.IsCancellationRequested)
                {
                    log.LogWarning(ex, "Task {TaskId} lost its lease in phase {Phase}", task.Id, phase);
                    return;
                }
                catch (OperationCanceledException) when (tokens.Cancel.IsCancellationRequested)
                {
                    var current = await harness.Storage.GetTaskAsync(task.Id, CancellationToken.None);
                    await AbortAsync(harness, exec, phase, ctx.State, wakeSignals, AbortReason.Cancelled, "cancelled", current?.CancelReason ?? "The task was cancelled.");
                    return;
                }
                catch (OperationCanceledException) when (tokens.Stop.IsCancellationRequested)
                {
                    await ReleaseAsync(harness, exec, phase);
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    await RetryOrFailAsync(harness, exec, phase, ctx.State, wakeSignals, ++attempts, ex);
                    return;
                }
                finally
                {
                    DurableTelemetry.PhaseDuration.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds, new KeyValuePair<string, object?>("task.kind", task.Kind));
                }
            }

            var consume = wakeSignals.Select(s => s.Id).ToList();
            var builder = exec.NewBuilder();
            builder.AddRange(tx);
            var stateNode = DurableJson.ToRequiredNode(outcome.State, exec.Json);
            switch (outcome)
            {
                case PhaseOutcome<TState>.Failed failed:
                    await AbortAsync(harness, exec, phase, failed.State, wakeSignals, AbortReason.Failed, failed.Code, failed.Message, tx);
                    return;

                case PhaseOutcome<TState>.Completed completed:
                    builder.Add(new UpdateTaskOp(new TaskUpdate
                    {
                        Status = DurableTaskStatus.Completed,
                        Phase = phase,
                        State = stateNode,
                        KindVersion = exec.KindVersion,
                        Result = completed.Result?.DeepClone(),
                        ConsumeSignals = consume,
                    }));
                    await FinishAsync(harness, exec, builder, phase, state, wakeSignals, attempts);
                    return;

                case PhaseOutcome<TState>.SleepUntil sleep:
                    builder.Add(new UpdateTaskOp(new TaskUpdate
                    {
                        Status = DurableTaskStatus.Sleeping,
                        Phase = sleep.Phase,
                        State = stateNode,
                        KindVersion = exec.KindVersion,
                        WakeAt = sleep.Until,
                        Waits = sleep.Waits.Count > 0 ? new TaskWaits(sleep.Waits) : null,
                        PhaseAttempt = 0,
                        ConsumeSignals = consume,
                    }));
                    await FinishAsync(harness, exec, builder, phase, state, wakeSignals, attempts);
                    return;

                case PhaseOutcome<TState>.ChildrenWait wait when wait.Children.Count > 0:
                    builder.Add(new UpdateTaskOp(new TaskUpdate
                    {
                        Status = DurableTaskStatus.Sleeping,
                        Phase = wait.Phase,
                        State = stateNode,
                        KindVersion = exec.KindVersion,
                        Waits = new TaskWaits([.. wait.Children.Select(id => new SignalWait(BuiltinSignals.Child, id.ToString()))], All: true),
                        PhaseAttempt = 0,
                        ConsumeSignals = consume,
                    }));
                    await FinishAsync(harness, exec, builder, phase, state, wakeSignals, attempts);
                    return;

                case PhaseOutcome<TState>.ChildrenWait or PhaseOutcome<TState>.NextPhase:
                    var next = outcome is PhaseOutcome<TState>.NextPhase n ? n.Phase : ((PhaseOutcome<TState>.ChildrenWait)outcome).Phase;
                    // Continue in this worker: keep the lease and mark the next phase as started once.
                    builder.Add(new UpdateTaskOp(new TaskUpdate
                    {
                        Status = DurableTaskStatus.Running,
                        Phase = next,
                        State = stateNode,
                        KindVersion = exec.KindVersion,
                        KeepLease = true,
                        PhaseAttempt = 1,
                        ConsumeSignals = consume,
                    }));
                    if (!await FinishAsync(harness, exec, builder, phase, state, wakeSignals, attempts))
                    {
                        return;
                    }
                    exec.CommittedState = stateNode;
                    exec.Waits = null;
                    phase = next;
                    state = outcome.State;
                    wakeSignals = [];
                    children = [];
                    isRerun = false;
                    attempts = 0;
                    if (tokens.Cancel.IsCancellationRequested)
                    {
                        var current = await harness.Storage.GetTaskAsync(task.Id, CancellationToken.None);
                        await AbortAsync(harness, exec, phase, state, [], AbortReason.Cancelled, "cancelled", current?.CancelReason ?? "The task was cancelled.");
                        return;
                    }
                    if (tokens.Stop.IsCancellationRequested)
                    {
                        await ReleaseAsync(harness, exec, phase);
                        return;
                    }
                    if (tokens.LeaseLost.IsCancellationRequested)
                    {
                        return;
                    }
                    continue;

                default:
                    throw new UnreachableException();
            }
        }
    }

    /// <summary>Commits a phase outcome. A rejected commit counts as a phase failure, except when the lease is gone.</summary>
    private async Task<bool> FinishAsync(
        DurableHarness harness, TaskExecution exec, CommitBuilder builder, string phase, TState state, IReadOnlyList<SignalRecord> wakeSignals, int attempts)
    {
        var result = await exec.TryCommitAsync(builder, CancellationToken.None);
        if (result.Succeeded)
        {
            return true;
        }
        if (result.Failure is CommitFailure.LeaseLost or CommitFailure.TaskNotFound)
        {
            harness.Log.LogWarning("Task {TaskId} lost its lease before committing phase {Phase}", exec.TaskId, phase);
            return false;
        }
        await RetryOrFailAsync(harness, exec, phase, state, wakeSignals, attempts + 1, new DurableCommitException(result.Failure));
        return false;
    }

    private async Task RetryOrFailAsync(
        DurableHarness harness, TaskExecution exec, string phase, TState state, IReadOnlyList<SignalRecord> wakeSignals, int attempts, Exception ex)
    {
        harness.Log.LogError(ex, "Phase {Phase} of task {TaskId} failed (attempt {Attempt})", phase, exec.TaskId, attempts);
        if (attempts >= harness.Options.MaxPhaseAttempts)
        {
            await AbortAsync(harness, exec, phase, state, wakeSignals, AbortReason.Failed, "phase_failed", ex.Message, attempts: attempts);
            return;
        }
        var delays = harness.Options.PhaseRetryDelays;
        var delay = delays.Count == 0 ? TimeSpan.Zero : delays[Math.Min(attempts - 1, delays.Count - 1)];
        var builder = exec.NewBuilder();
        builder.Add(new UpdateTaskOp(new TaskUpdate
        {
            Status = DurableTaskStatus.Sleeping,
            Phase = phase,
            State = exec.CommittedState,
            KindVersion = exec.KindVersion,
            WakeAt = harness.Time.GetUtcNow() + delay,
            Waits = exec.Waits,
            Error = new TaskError("phase_exception", ex.Message, attempts),
        }));
        await exec.TryCommitAsync(builder, CancellationToken.None);
    }

    /// <summary>Gives the task back on shutdown; the phase reruns (as a rerun) after the restart.</summary>
    private static async Task ReleaseAsync(DurableHarness harness, TaskExecution exec, string phase)
    {
        var builder = exec.NewBuilder();
        builder.Add(new UpdateTaskOp(new TaskUpdate
        {
            Status = DurableTaskStatus.Pending,
            Phase = phase,
            State = exec.CommittedState,
            KindVersion = exec.KindVersion,
            Waits = exec.Waits,
        }));
        try
        {
            await exec.TryCommitAsync(builder, CancellationToken.None);
        }
        catch (DurableCrashException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            harness.Log.LogWarning(ex, "Could not release task {TaskId} on shutdown; its lease will expire", exec.TaskId);
        }
    }

    /// <summary>How often an abort is tried when its commit meets a concurrent state doc write.</summary>
    private const int AbortCommitAttempts = 5;

    /// <summary>
    /// Calls <see cref="TaskDefinition{TState}.OnAbortAsync"/> and commits the terminal status, cancelling open children.
    /// A state doc written between OnAbortAsync's reads and the commit (a message submitted to the thread while its run
    /// is stopped) rejects the commit: then OnAbortAsync runs again on a fresh copy of the state, since it may change it,
    /// instead of leaving the task to its lease.
    /// </summary>
    private async Task AbortAsync(
        DurableHarness harness,
        TaskExecution exec,
        string phase,
        TState state,
        IReadOnlyList<SignalRecord> wakeSignals,
        AbortReason reason,
        string code,
        string message,
        CommitBuilder? phaseTx = null,
        int attempts = 0)
    {
        var stateNode = DurableJson.ToRequiredNode(state, exec.Json);
        for (var attempt = 1; ; attempt++)
        {
            var fresh = DurableJson.FromNode<TState>(stateNode.DeepClone(), exec.Json);
            var result = await TryAbortAsync(harness, exec, phase, fresh, wakeSignals, reason, code, message, phaseTx, attempts);
            if (result.Succeeded)
            {
                return;
            }
            if (result.Failure != CommitFailure.StateDocConflict || attempt == AbortCommitAttempts)
            {
                harness.Log.LogWarning("Could not end task {TaskId}: {Failure}", exec.TaskId, result.Failure);
                return;
            }
        }
    }

    private async Task<CommitResult> TryAbortAsync(
        DurableHarness harness,
        TaskExecution exec,
        string phase,
        TState state,
        IReadOnlyList<SignalRecord> wakeSignals,
        AbortReason reason,
        string code,
        string message,
        CommitBuilder? phaseTx,
        int attempts)
    {
        await using var scope = harness.Scopes.CreateAsyncScope();
        var ctx = new TaskContext<TState>(exec, phase, state, isRerun: false, 0, wakeSignals, [], scope.ServiceProvider);
        if (phaseTx is not null)
        {
            ctx.Tx.AddRange(phaseTx);
        }
        try
        {
            await definition.OnAbortAsync(ctx, reason, CancellationToken.None);
        }
        catch (DurableCrashException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            harness.Log.LogError(ex, "OnAbortAsync of task {TaskId} ({Kind}) failed", exec.TaskId, definition.Name);
        }
        var builder = exec.NewBuilder();
        builder.AddRange(ctx.Tx);
        foreach (var child in await harness.OpenDescendantsAsync(exec.TaskId, CancellationToken.None))
        {
            builder.Add(new RequestCancelOp(child, $"The parent task ended: {code}."));
        }
        builder.Add(new UpdateTaskOp(new TaskUpdate
        {
            Status = reason == AbortReason.Cancelled ? DurableTaskStatus.Cancelled : DurableTaskStatus.Failed,
            Phase = phase,
            State = DurableJson.ToRequiredNode(ctx.State, exec.Json),
            KindVersion = exec.KindVersion,
            Error = new TaskError(code, message, attempts),
            ConsumeSignals = [.. wakeSignals.Select(s => s.Id)],
        }));
        return await exec.TryCommitAsync(builder, CancellationToken.None);
    }
}
