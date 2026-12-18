using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Runtime.Notifications;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Threads;

namespace Otomo.Runtime.Tasks;

/// <summary>What the end of a run records, whichever harness ran it.</summary>
public sealed record RunTotals(
    Guid RunId,
    Guid ThreadId,
    Guid AgentId,
    Guid AgentVersionId,
    RunOrigin Origin,
    DateTimeOffset? StartedAt,
    TimeSpan ActiveDuration,
    int StepCount,
    long InputTokens,
    long OutputTokens,
    long CachedInputTokens,
    long CostMicroUsd);

/// <summary>
/// Ends a run in a commit: run row, run status event, the thread's next queued run, <c>thread.updated</c>, notifications
/// and telemetry (spec 06 §6.1 <c>finish</c>; spec 08 §6.2 <c>finish</c>).
/// </summary>
public static class RunFinalizer
{
    /// <summary>Completed runs shorter than this notify only when they did not start from the user.</summary>
    public static readonly TimeSpan NotifyCompletedAfter = TimeSpan.FromMinutes(1);

    public static async Task FinalizeAsync(CommitBuilder tx, IServiceProvider services, RunTotals run, RunOutcome outcome, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(outcome);
        var storage = services.GetRequiredService<IDurableStorage>();
        var store = services.GetRequiredService<IRuntimeStore>();
        tx.Project(new RunFinished(run.RunId, outcome.Status, now, outcome.ErrorCode, outcome.ErrorMessage, run.StepCount,
            run.InputTokens, run.OutputTokens, run.CachedInputTokens, run.CostMicroUsd));
        ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(run.RunId, run.ThreadId, run.AgentId, outcome.Status, outcome.ErrorCode, outcome.ErrorMessage));

        // The next queued message starts right away; the queue doc is always written to catch concurrent changes.
        await QueuedRuns.StartNextAsync(services, tx, storage, run.ThreadId, run.AgentId, run.AgentVersionId, ct);

        var thread = await store.GetThreadAsync(run.ThreadId, ct);
        if (thread is not null)
        {
            ThreadEvents.EmitThreadUpdated(tx, thread, lastEntryAt: now);
        }
        // Guest runs (spec 23 §6.8) say they answered through the mention task's GuestReplied; their failures still notify.
        var notify = outcome.Status == RunStatus.Failed
            || (outcome.Status == RunStatus.Completed && run.Origin != RunOrigin.Mention
                && (run.Origin != RunOrigin.User || run.ActiveDuration >= NotifyCompletedAfter));
        if (notify)
        {
            var agent = await store.GetAgentAsync(run.AgentId, ct);
            var name = agent?.Name ?? "The agent";
            var failed = outcome.Status == RunStatus.Failed;
            NotificationCommits.Request(
                tx,
                failed ? NotificationKind.RunFailed : NotificationKind.RunCompleted,
                failed ? $"{name} failed" : $"{name} finished",
                failed ? outcome.ErrorMessage ?? "The run failed." : thread?.Title ?? "",
                run.AgentId,
                run.ThreadId,
                now);
        }
        RuntimeTelemetry.EndRun(run.RunId, outcome.Status, outcome.ErrorCode, run.StartedAt is { } at ? now - at : null,
            run.InputTokens, run.OutputTokens, run.CostMicroUsd);
    }
}
