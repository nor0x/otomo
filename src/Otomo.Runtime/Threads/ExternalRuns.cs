using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Runtime.Tasks;

namespace Otomo.Runtime.Threads;

/// <summary>Everything a new run's task needs, whichever harness runs it.</summary>
public sealed record RunStartArgs(
    Guid RunId,
    Guid ThreadId,
    Guid AgentId,
    Guid AgentVersionId,
    Guid SubmissionId,
    RunOrigin Origin,
    Guid? UserId,
    Guid? ParentRunId,
    Guid? JobRunId,
    Guid? OutputTypeId,
    Guid? ParentTaskId);

/// <summary>
/// Starts the run task of an external-CLI agent (spec 08 §6.2, <c>otomo.external-run</c>). Registered by
/// <c>Otomo.ExternalHarness</c>; without it, submissions to external agents are rejected with <c>harness_not_supported</c>.
/// </summary>
public interface IExternalRunStarter
{
    void Start(CommitBuilder tx, RunStartArgs args);
}

/// <summary>Starts a run with the task of the agent's harness: the router and the end of every run use it.</summary>
public static class RunStarts
{
    /// <summary>
    /// Starts the run in <paramref name="tx"/> with the task for <paramref name="harness"/>; false when this server has no
    /// task for it.
    /// </summary>
    public static bool TryStart(CommitBuilder tx, HarnessKind harness, RunStartArgs args, RunTaskDefinition runTask, IExternalRunStarter? external)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(runTask);
        if (harness == HarnessKind.ExternalCli)
        {
            if (external is null)
            {
                return false;
            }
            external.Start(tx, args);
            return true;
        }
        tx.StartTask(runTask,
            RunTaskDefinition.NewState(args.RunId, args.ThreadId, args.AgentId, args.AgentVersionId, args.SubmissionId, args.Origin, args.UserId,
                args.ParentRunId, args.JobRunId, args.OutputTypeId),
            RunTaskDefinition.StartOptions(args.RunId, args.ThreadId, args.ParentTaskId));
        return true;
    }

    /// <summary>The start arguments of a queued run.</summary>
    public static RunStartArgs FromQueued(QueuedRun next, Guid threadId, Agent agent)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(agent);
        return new RunStartArgs(next.RunId, threadId, agent.Id, agent.CurrentVersionId, next.SubmissionId, next.Origin, next.UserId, next.ParentRunId,
            next.JobRunId, next.OutputTypeId, next.ParentTaskId);
    }
}
