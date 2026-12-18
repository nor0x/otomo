using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tasks;

namespace Otomo.Runtime.Threads;

/// <summary>What a queued run's parent task is told when the run is taken off the queue before it started (D26).</summary>
public sealed record RunEndedSignal(RunStatus Status);

/// <summary>Runs waiting in a thread's queue (spec 06 §5.2): they have a run row but no task yet.</summary>
public static class QueuedRuns
{
    /// <summary>
    /// Sent to a queued run's parent task (<see cref="QueuedRun.ParentTaskId"/>) when the run is cancelled before it got a
    /// task; the key is the run's ID. A run that has a task tells its parent through <see cref="BuiltinSignals.Child"/>.
    /// </summary>
    public static readonly SignalDefinition<RunEndedSignal> RunEnded = new("otomo.run.ended");

    /// <summary>
    /// At the end of a run (in its final commit): starts the thread's next queued run with the task of the agent's harness,
    /// or clears the active run. The queue doc is always written, so a concurrent change makes the commit retry.
    /// </summary>
    public static async Task StartNextAsync(
        IServiceProvider services, CommitBuilder tx, IDurableStorage storage, Guid threadId, Guid agentId, Guid agentVersionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(storage);
        var queueDoc = await storage.GetStateDocAsync(threadId, ThreadDocs.Queue, ct);
        var queue = queueDoc is null ? [] : EntryJson.Read<QueueDoc>(queueDoc.Value)?.Items ?? [];
        var started = false;
        if (queue.Count > 0)
        {
            // A deleted agent still gets a native run, which ends at once with agent_not_found.
            var agent = await services.GetRequiredService<IRuntimeStore>().GetAgentAsync(agentId, ct)
                ?? new Core.Entities.Agent { Id = agentId, CurrentVersionId = agentVersionId, HarnessKind = HarnessKind.Native };
            var next = queue[0];
            started = RunStarts.TryStart(tx, agent.HarnessKind, RunStarts.FromQueued(next, threadId, agent),
                services.GetRequiredService<RunTaskDefinition>(), services.GetService<IExternalRunStarter>());
            if (started)
            {
                tx.SetStateDoc(threadId, ThreadDocs.ActiveRun, new ActiveRunDoc(next.RunId));
            }
        }
        if (!started)
        {
            tx.DeleteStateDoc(threadId, ThreadDocs.ActiveRun);
        }
        tx.SetStateDoc(threadId, ThreadDocs.Queue, new QueueDoc([.. queue.Skip(started ? 1 : 0)]), queueDoc?.Version ?? 0);
    }

    /// <summary>
    /// Takes a queued run off the thread's queue and ends it as cancelled. False when the run is not in the queue (it has
    /// started, or it ended).
    /// </summary>
    public static async Task<bool> CancelAsync(
        DurableHarness harness, IDurableStorage storage, TimeProvider time, Guid threadId, Guid runId, Guid agentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(harness);
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(time);
        for (var attempt = 1; ; attempt++)
        {
            var doc = await storage.GetStateDocAsync(threadId, ThreadDocs.Queue, ct);
            var items = doc is null ? [] : EntryJson.Read<QueueDoc>(doc.Value)?.Items ?? [];
            if (items.Find(i => i.RunId == runId) is not { } queued)
            {
                return false;
            }
            var now = time.GetUtcNow();
            try
            {
                await harness.CommitAsync(tx =>
                {
                    tx.SetStateDoc(threadId, ThreadDocs.Queue, new QueueDoc([.. items.Where(i => i.RunId != runId)]), doc?.Version ?? 0);
                    tx.Project(new RunFinished(runId, RunStatus.Cancelled, now, null, null, 0, 0, 0, 0, 0));
                    ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(runId, threadId, agentId, RunStatus.Cancelled));
                    if (queued.ParentTaskId is { } parent)
                    {
                        tx.Signal(parent, RunEnded, runId.ToString(), new RunEndedSignal(RunStatus.Cancelled));
                    }
                }, ct);
                return true;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < 5)
            {
                // The queue changed at the same moment; read it again.
            }
        }
    }
}
