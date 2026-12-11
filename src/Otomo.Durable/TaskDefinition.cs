using System.Text.Json.Nodes;

namespace Otomo.Durable;

/// <summary>Code for one task kind: a state machine of named phases (spec 07 §5.4).</summary>
public abstract class TaskDefinition<TState> where TState : class
{
    /// <summary>The task kind stored in <c>durable_tasks.kind</c>, e.g. <c>otomo.run</c>.</summary>
    public abstract string Name { get; }

    public virtual int Version => 1;

    public abstract string InitialPhase { get; }

    public abstract IReadOnlyDictionary<string, PhaseHandler<TState>> Phases { get; }

    /// <summary>How often a crashed run (expired lease) may restart before the task fails.</summary>
    public virtual int RestartLimit => 5;

    public virtual TimeSpan LeaseDuration => TimeSpan.FromSeconds(30);

    /// <summary>Called once when the task is cancelled or fails; its <see cref="TaskContext{TState}.Tx"/> joins the final commit.</summary>
    public virtual ValueTask OnAbortAsync(TaskContext<TState> ctx, AbortReason reason, CancellationToken ct) => default;
}

/// <summary>Implemented by definitions whose <see cref="TaskDefinition{TState}.Version"/> went up (spec 07 §6.6).</summary>
public interface IMigratingTaskDefinition<out TState> where TState : class
{
    /// <summary>Converts the state written by version <paramref name="fromVersion"/>.</summary>
    TState Migrate(int fromVersion, JsonNode oldState);
}

public delegate Task<PhaseOutcome<TState>> PhaseHandler<TState>(TaskContext<TState> ctx, CancellationToken ct) where TState : class;

/// <summary>How a phase ends. It is committed together with the phase's <see cref="TaskContext{TState}.Tx"/>.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000", Justification = "Spec 07 §5.4: phases return PhaseOutcome<TState>.Next(...) and friends.")]
public abstract record PhaseOutcome<TState> where TState : class
{
    private PhaseOutcome(TState state) => State = state;

    public TState State { get; }

    public static PhaseOutcome<TState> Next(string phase, TState state) => new NextPhase(phase, state);

    public static PhaseOutcome<TState> Sleep(string nextPhase, TState state, DateTimeOffset? until = null, params SignalWait[] waits)
    {
        if (until is null && waits.Length == 0)
        {
            throw new ArgumentException("A sleep needs a time, a signal, or both.", nameof(waits));
        }
        return new SleepUntil(nextPhase, state, until, waits);
    }

    public static PhaseOutcome<TState> WaitForChildren(string nextPhase, TState state, params Guid[] childTaskIds) =>
        new ChildrenWait(nextPhase, state, childTaskIds);

    public static PhaseOutcome<TState> Complete(TState state, JsonNode? result = null) => new Completed(state, result);

    public static PhaseOutcome<TState> Fail(TState state, string code, string message) => new Failed(state, code, message);

    public sealed record NextPhase(string Phase, TState NextState) : PhaseOutcome<TState>(NextState);

    public sealed record SleepUntil(string Phase, TState NextState, DateTimeOffset? Until, IReadOnlyList<SignalWait> Waits) : PhaseOutcome<TState>(NextState);

    public sealed record ChildrenWait(string Phase, TState NextState, IReadOnlyList<Guid> Children) : PhaseOutcome<TState>(NextState);

    public sealed record Completed(TState FinalState, JsonNode? Result) : PhaseOutcome<TState>(FinalState);

    public sealed record Failed(TState FinalState, string Code, string Message) : PhaseOutcome<TState>(FinalState);
}

public sealed record SignalWait(string SignalName, string Key);

/// <summary>A typed external event delivered to a task by key (spec 07 §6.2).</summary>
public sealed class SignalDefinition<T>(string name, Func<T, bool>? validate = null)
{
    public string Name { get; } = name;

    public bool IsValid(T value) => validate?.Invoke(value) ?? true;

    public SignalWait Wait(string key) => new(Name, key);
}

/// <summary>Signals the harness sends itself.</summary>
public static class BuiltinSignals
{
    /// <summary>A child task reached a terminal status; the key is the child's ID.</summary>
    public const string Child = "durable.child";

    /// <summary>The task was asked to cancel; the key is <c>cancel</c>.</summary>
    public const string Cancel = "durable.cancel";

    /// <summary>A submission was attached to the task (spec 07 §5.2); the key is the submission's ID.</summary>
    public const string Submission = "durable.submission";
}
