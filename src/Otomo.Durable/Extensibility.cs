using System.Text.Json.Nodes;

namespace Otomo.Durable;

/// <summary>Receives UI deltas of streaming entries (spec 07 §5.5); never persisted. otomo sends them as <c>entry.delta</c>.</summary>
public interface IEphemeralSink
{
    ValueTask PublishDeltaAsync(Guid conversationId, long seq, object delta, CancellationToken ct);
}

/// <summary>Told in process after a commit that wrote outbox rows (spec 07 §5.7). Reads them from the storage.</summary>
public interface IOutboxListener
{
    void OnOutboxWritten();
}

/// <summary>Applies domain projection changes inside the storage's transaction (spec 07 §5.6).</summary>
public interface IProjectionHandler<in TContext>
{
    ValueTask ApplyAsync(IReadOnlyList<object> changes, TContext context, CancellationToken ct);
}

/// <summary>
/// Test hooks to simulate crashes (spec 07 DH-10). Throwing <see cref="DurableCrashException"/> from a hook makes the harness
/// behave like a killed process: it stops and writes nothing more.
/// </summary>
public interface IDurableFaultInjector
{
    /// <summary>Before a commit reaches the storage.</summary>
    ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct);

    /// <summary>After a commit succeeded, before anyone is told about it.</summary>
    ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct);

    /// <summary>After a phase handler returned, before its outcome is committed.</summary>
    ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct);
}

/// <summary>A simulated process crash (fault injection).</summary>
public sealed class DurableCrashException(string message) : Exception(message);

/// <summary>
/// Decides what a submission does (spec 07 §5.2): start a task, attach to a running one, or reject. Runs as part of the
/// submission's commit; submissions of one conversation are routed one at a time.
/// </summary>
public interface ISubmissionRouter
{
    ValueTask<RouteDecision> RouteAsync(SubmissionContext ctx, CancellationToken ct);
}

public sealed class SubmissionContext
{
    internal SubmissionContext(Guid conversationId, SubmissionRecord submission, CommitBuilder tx, IDurableReader reader)
    {
        ConversationId = conversationId;
        Submission = submission;
        Tx = tx;
        Reader = reader;
    }

    public Guid ConversationId { get; }

    public SubmissionRecord Submission { get; }

    /// <summary>Committed together with the submission insert.</summary>
    public CommitBuilder Tx { get; }

    public IDurableReader Reader { get; }
}

public abstract record RouteDecision
{
    private RouteDecision()
    {
    }

    /// <summary>
    /// A task created with <see cref="SubmissionContext.Tx"/>. <paramref name="Result"/> is stored with the submission and
    /// returned by <see cref="DurableHarness.SubmitAsync"/>, also for repeats.
    /// </summary>
    public sealed record StartTask(Guid TaskId, JsonObject? Result = null) : RouteDecision;

    /// <summary>Attached to an existing task, e.g. steering an active run; <paramref name="Result"/> as for <see cref="StartTask"/>.</summary>
    public sealed record Attached(Guid TaskId, JsonObject? Result = null) : RouteDecision;

    public sealed record Rejected(string Code, string Message) : RouteDecision;
}
