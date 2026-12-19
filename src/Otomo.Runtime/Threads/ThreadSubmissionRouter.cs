using Otomo.Core;
using Otomo.Core.Entries;
using Otomo.Core.Mentions;
using Otomo.Durable;
using Otomo.Runtime.Mentions;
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

    /// <summary>A <c>host.resume</c> for a run that is not waiting to start anymore (cancelled, or started).</summary>
    public const string RunNotQueued = "run_not_queued";
}

/// <summary>
/// Routes thread submissions (spec 06 §5.2): appends the <c>user.message</c> entry, then steers the active run (inbox),
/// queues behind it, or starts a new run. Runs inside the submission's commit, one submission per thread at a time.
/// External-CLI agents (spec 08 §6.2) start <c>otomo.external-run</c> instead of <c>otomo.run</c> and never steer: messages
/// sent while one of their runs is active are always queued.
/// A user message sent with <c>parseMentions</c> may address other agents (spec 23 §6.4): it then starts a mention task, and
/// the host's run, if the host was mentioned too, is created as a deferred run the mention task starts later.
/// </summary>
public sealed class ThreadSubmissionRouter(
    IRuntimeStore store, RunTaskDefinition runTask, TimeProvider time, IExternalRunStarter? external = null, IMentionTaskStarter? mentions = null)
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
        if (submission.Type == SubmissionTypes.HostResume)
        {
            return await ResumeHostAsync(ctx, thread, agent, input, ct);
        }
        var runId = input.RunId == Guid.Empty ? Guid.CreateVersion7(time.GetUtcNow()) : input.RunId;
        var origin = SubmissionTypes.OriginOf(submission.Type);
        var now = time.GetUtcNow();
        var threadId = thread.Id;
        var tx = ctx.Tx;
        // Mentions are parsed only for the user's own messages sent with parseMentions, and only where mentions are offered.
        // A UI action only ever comes from the user's own click (spec 27 §6.4): never from jobs, webhooks or other agents.
        var uiAction = submission.Type == SubmissionTypes.UserMessage ? input.UiAction : null;
        var parsing = input.ParseMentions && uiAction is null && submission.Type == SubmissionTypes.UserMessage && mentions is not null;
        var guestRows = parsing ? await store.GetThreadGuestsAsync(threadId, ct) : [];
        var resolution = parsing ? await ResolveMentionsAsync(ctx, input.Text, agent, guestRows, ct) : MentionResolution.None;
        var message = new UserMessagePayload(input.Text, input.Attachments, SubmissionTypes.SourceOf(submission.Type))
        {
            Mentions = [.. resolution.Mentions],
            AddressesHost = resolution.AddressesHost,
            UiAction = uiAction,
        };
        var result = parsing
            ? new SubmissionMentions(
                resolution.Mentions, resolution.Ignored,
                [.. resolution.Guests.Select(g => new GuestTurnRef(g, guestRows.FirstOrDefault(r => r.AgentId == g)?.GuestThreadId))],
                resolution.AddressesHost).ToResult()
            : null;

        if (resolution.Guests.Count > 0)
        {
            // Guests (spec 23 §6.4.5): the message neither steers nor queues the host. A mentioned host gets a deferred run,
            // held by the mention task, which starts it after every guest has answered.
            var hostRunId = resolution.AddressesHost ? runId : (Guid?)null;
            var mentionEntry = ThreadEvents.AppendEntry(tx, threadId, EntryTypes.UserMessage, message, hostRunId, now);
            if (hostRunId is { } deferred)
            {
                tx.Project(new RunCreated(deferred, agent.Id, agent.CurrentVersionId, threadId, submission.Id, origin, null));
                ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(deferred, threadId, agent.Id, RunStatus.Queued));
            }
            ThreadEvents.EmitThreadUpdated(tx, thread, lastEntryAt: now);
            var taskId = mentions!.Start(tx, new MentionTaskStart(threadId, agent.Id, mentionEntry.EntryId, hostRunId, resolution.Guests, input.UserId));
            return new RouteDecision.StartTask(taskId, result);
        }

        var activeRunId = await ActiveRunAsync(ctx, threadId, ct);
        // External CLIs take one message per turn: there is no steering (spec 08 §6.2).
        // UI actions are queued, never steered (spec 27 §6.3).
        var mode = agent.HarnessKind == HarnessKind.ExternalCli || uiAction is not null
            ? SubmissionMode.Queue
            : input.Mode ?? SubmissionTypes.DefaultMode(submission.Type);
        if (activeRunId is { } active && mode == SubmissionMode.Steer)
        {
            var entry = ThreadEvents.AppendEntry(tx, threadId, EntryTypes.UserMessage, message, active, now);
            var inbox = await ctx.Reader.GetStateDocAsync(threadId, ThreadDocs.Inbox, ct);
            var ids = inbox is null ? [] : EntryJson.Read<InboxDoc>(inbox.Value)?.EntryIds ?? [];
            tx.SetStateDoc(threadId, ThreadDocs.Inbox, new InboxDoc([.. ids, entry.EntryId]), inbox?.Version ?? 0);
            ThreadEvents.EmitThreadUpdated(tx, thread, lastEntryAt: now);
            return new RouteDecision.Attached(active, result);
        }

        if (submission.Type == SubmissionTypes.MentionPrompt && input.MentionContext is { } mentionContext)
        {
            // The host conversation goes first, as its own entry: retries and the auto-approver never read it as the user's words.
            ThreadEvents.AppendEntry(tx, threadId, EntryTypes.MentionContext, mentionContext, runId, now);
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
            return new RouteDecision.Attached(running, result);
        }

        RunStarts.TryStart(tx, agent.HarnessKind,
            new RunStartArgs(runId, threadId, agent.Id, agent.CurrentVersionId, submission.Id, origin, input.UserId, input.ParentRunId,
                input.JobRunId, input.OutputTypeId, input.ParentTaskId),
            runTask, external);
        tx.SetStateDoc(threadId, ThreadDocs.ActiveRun, new ActiveRunDoc(runId));
        return new RouteDecision.StartTask(runId, result);
    }

    /// <summary>
    /// <c>host.resume</c> (spec 23 §6.5 <c>finish</c>): starts the deferred host run, or queues it behind the thread's active run.
    /// Its run row and its <c>user.message</c> exist since the mention; nothing is appended.
    /// </summary>
    private async Task<RouteDecision> ResumeHostAsync(
        SubmissionContext ctx, Core.Entities.AgentThread thread, Core.Entities.Agent agent, ThreadSubmission input, CancellationToken ct)
    {
        var run = await store.GetRunAsync(input.RunId, ct);
        var mentionTask = input.MentionTaskId is { } mentionTaskId ? await ctx.Reader.GetTaskAsync(mentionTaskId, ct) : null;
        if (run is null || run.ThreadId != thread.Id || run.Status != RunStatus.Queued || await ctx.Reader.GetTaskAsync(run.Id, ct) is not null
            || mentionTask is { CancelRequested: true })
        {
            return new RouteDecision.Rejected(SubmissionErrors.RunNotQueued, "The run is not waiting to start.");
        }
        var tx = ctx.Tx;
        if (await ActiveRunAsync(ctx, thread.Id, ct) is { } active)
        {
            var queue = await ctx.Reader.GetStateDocAsync(thread.Id, ThreadDocs.Queue, ct);
            var items = queue is null ? [] : EntryJson.Read<QueueDoc>(queue.Value)?.Items ?? [];
            if (items.All(i => i.RunId != run.Id))
            {
                items.Add(new QueuedRun(run.Id, run.SubmissionId, input.EntryId ?? Guid.Empty, run.Origin, input.UserId, null));
            }
            tx.SetStateDoc(thread.Id, ThreadDocs.Queue, new QueueDoc(items), queue?.Version ?? 0);
            return new RouteDecision.Attached(active);
        }
        RunStarts.TryStart(tx, agent.HarnessKind,
            new RunStartArgs(run.Id, thread.Id, agent.Id, agent.CurrentVersionId, run.SubmissionId, run.Origin, input.UserId, null, null, null, null),
            runTask, external);
        tx.SetStateDoc(thread.Id, ThreadDocs.ActiveRun, new ActiveRunDoc(run.Id));
        return new RouteDecision.StartTask(run.Id);
    }

    /// <summary>Parses the text and resolves the mentions against the workspace's agents (spec 23 §6.4.2–4).</summary>
    private async Task<MentionResolution> ResolveMentionsAsync(
        SubmissionContext ctx, string text, Core.Entities.Agent host, IReadOnlyList<Core.Entities.ThreadGuest> guestRows, CancellationToken ct)
    {
        var parsed = MentionParser.Parse(text);
        if (parsed.Count == 0)
        {
            return MentionResolution.None;
        }
        var agents = await store.GetAgentsBySlugsAsync([.. parsed.Select(m => m.Slug)], ct);
        var candidates = agents.ToDictionary(
            a => a.Slug, a => new MentionCandidate(a.Id, a.Slug, a.Enabled, a.ArchivedAt is not null, a.HarnessKind), StringComparer.Ordinal);
        // A guest whose thread for this conversation has an active run (its previous turn, or the user chatting there) is busy.
        var busy = new HashSet<Guid>();
        foreach (var row in guestRows.Where(r => candidates.Values.Any(c => c.AgentId == r.AgentId)))
        {
            if (await ActiveRunAsync(ctx, row.GuestThreadId, ct) is not null)
            {
                busy.Add(row.AgentId);
            }
        }
        return MentionAddressing.Resolve(parsed, candidates, host.Id, host.HarnessKind, busy.Contains);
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
