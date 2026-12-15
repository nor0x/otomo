using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tasks;

namespace Otomo.Runtime.Threads;

/// <summary>Error codes of thread submissions.</summary>
public static class SubmissionErrors
{
    public const string AgentDisabled = "agent_disabled";
    public const string ThreadNotFound = "thread_not_found";
    public const string UnknownType = "unknown_submission_type";
    public const string HarnessNotSupported = "harness_not_supported";
}

/// <summary>
/// Routes thread submissions (spec 06 §5.2): appends the <c>user.message</c> entry, then steers the active run (inbox),
/// queues behind it, or starts a new run. Runs inside the submission's commit, one submission per thread at a time.
/// External-CLI agents (spec 08 §6.2) start <c>otomo.external-run</c> instead of <c>otomo.run</c> and never steer: messages
/// sent while one of their runs is active are always queued.
/// </summary>
public sealed class ThreadSubmissionRouter(IRuntimeStore store, RunTaskDefinition runTask, TimeProvider time, IExternalRunStarter? external = null)
    : ISubmissionRouter
{
    public async ValueTask<RouteDecision> RouteAsync(SubmissionContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var submission = ctx.Submission;
        if (!SubmissionTypes.IsKnown(submission.Type))
        {
            return new RouteDecision.Rejected(SubmissionErrors.UnknownType, $"Threads do not accept submissions of type {submission.Type}.");
        }
        var thread = await store.GetThreadAsync(ctx.ConversationId, ct);
        if (thread is null)
        {
            return new RouteDecision.Rejected(SubmissionErrors.ThreadNotFound, "The thread does not exist.");
        }
        var agent = await store.GetAgentAsync(thread.AgentId, ct);
        if (agent is null || !agent.Enabled || agent.ArchivedAt is not null)
        {
            return new RouteDecision.Rejected(SubmissionErrors.AgentDisabled, "The agent is disabled or archived.");
        }
        if (agent.HarnessKind == HarnessKind.ExternalCli && external is null)
        {
            return new RouteDecision.Rejected(SubmissionErrors.HarnessNotSupported, "This server cannot run external CLI agents.");
        }

        var input = ThreadSubmission.FromJson(submission.Payload);
        var runId = input.RunId == Guid.Empty ? Guid.CreateVersion7(time.GetUtcNow()) : input.RunId;
        var origin = SubmissionTypes.OriginOf(submission.Type);
        var now = time.GetUtcNow();
        var threadId = thread.Id;
        var tx = ctx.Tx;
        var message = new UserMessagePayload(input.Text, input.Attachments, SubmissionTypes.SourceOf(submission.Type));

        var activeRunId = await ActiveRunAsync(ctx, threadId, ct);
        // External CLIs take one message per turn: there is no steering (spec 08 §6.2).
        var mode = agent.HarnessKind == HarnessKind.ExternalCli ? SubmissionMode.Queue : input.Mode ?? SubmissionTypes.DefaultMode(submission.Type);
        if (activeRunId is { } active && mode == SubmissionMode.Steer)
        {
            var entry = ThreadEvents.AppendEntry(tx, threadId, EntryTypes.UserMessage, message, active, now);
            var inbox = await ctx.Reader.GetStateDocAsync(threadId, ThreadDocs.Inbox, ct);
            var ids = inbox is null ? [] : EntryJson.Read<InboxDoc>(inbox.Value)?.EntryIds ?? [];
            tx.SetStateDoc(threadId, ThreadDocs.Inbox, new InboxDoc([.. ids, entry.EntryId]), inbox?.Version ?? 0);
            ThreadEvents.EmitThreadUpdated(tx, thread, lastEntryAt: now);
            return new RouteDecision.Attached(active);
        }

        var created = ThreadEvents.AppendEntry(tx, threadId, EntryTypes.UserMessage, message, runId, now);
        tx.Project(new RunCreated(runId, agent.Id, agent.CurrentVersionId, threadId, submission.Id, origin, input.ParentRunId, input.JobRunId));
        ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(runId, threadId, agent.Id, RunStatus.Queued));
        ThreadEvents.EmitThreadUpdated(tx, thread, lastEntryAt: now);
        if (activeRunId is { } running)
        {
            var queue = await ctx.Reader.GetStateDocAsync(threadId, ThreadDocs.Queue, ct);
            var items = queue is null ? [] : EntryJson.Read<QueueDoc>(queue.Value)?.Items ?? [];
            items.Add(new QueuedRun(runId, submission.Id, created.EntryId, origin, input.UserId, input.ParentRunId, input.ParentTaskId, input.JobRunId, input.OutputTypeId));
            tx.SetStateDoc(threadId, ThreadDocs.Queue, new QueueDoc(items), queue?.Version ?? 0);
            return new RouteDecision.Attached(running);
        }

        RunStarts.TryStart(tx, agent.HarnessKind,
            new RunStartArgs(runId, threadId, agent.Id, agent.CurrentVersionId, submission.Id, origin, input.UserId, input.ParentRunId,
                input.JobRunId, input.OutputTypeId, input.ParentTaskId),
            runTask, external);
        tx.SetStateDoc(threadId, ThreadDocs.ActiveRun, new ActiveRunDoc(runId));
        return new RouteDecision.StartTask(runId);
    }

    /// <summary>The thread's active run, if its task is still open (a stale doc of an ended task does not count).</summary>
    private static async Task<Guid?> ActiveRunAsync(SubmissionContext ctx, Guid threadId, CancellationToken ct)
    {
        var doc = await ctx.Reader.GetStateDocAsync(threadId, ThreadDocs.ActiveRun, ct);
        if (doc is null || EntryJson.Read<ActiveRunDoc>(doc.Value) is not { } active)
        {
            return null;
        }
        var task = await ctx.Reader.GetTaskAsync(active.RunId, ct);
        return task is not null && !task.Status.IsTerminal() ? active.RunId : null;
    }
}
