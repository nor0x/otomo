using Otomo.Durable;

namespace Otomo.Server.Mcp;

/// <summary>
/// Wakes in-process waiters after every commit that wrote events (a run's status among them), so a call of otomo's MCP
/// server can wait for a run to end without a durable task. Take <see cref="Next"/> before reading the state it waits
/// for: a commit in between then still wakes it.
/// </summary>
internal sealed class CommitPulse : IOutboxListener
{
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes after the next commit that wrote events.</summary>
    public Task Next => Volatile.Read(ref _next).Task;

    public void OnOutboxWritten() =>
        Interlocked.Exchange(ref _next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}
