using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Runtime.Notifications;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Tasks;
using Otomo.Runtime.Threads;

namespace Otomo.Runtime.Mentions;

/// <summary>Durable state of <see cref="MentionTaskDefinition"/> (spec 23 §6.5).</summary>
public sealed class MentionState
{
    public Guid HostThreadId { get; set; }

    /// <summary>The seq of the mention message; read from its entry when the task starts.</summary>
    public long MentionSeq { get; set; }

    public Guid MentionEntryId { get; set; }

    /// <summary>The deferred host run, when the host was mentioned too.</summary>
    public Guid? HostRunId { get; set; }

    public List<MentionGuest> Guests { get; set; } = [];

    // ---- beyond spec 23 §6.5 (see §9.1) ----

    public Guid HostAgentId { get; set; }

    public Guid? UserId { get; set; }

    /// <summary><c>finish</c> ran: the deferred host run was resumed or found ended; <c>OnAbortAsync</c> has nothing left to do.</summary>
    public bool Finalized { get; set; }
}

/// <summary>One guest of a mention task.</summary>
public sealed class MentionGuest
{
    public Guid AgentId { get; set; }

    /// <summary>The guest thread; set (with <see cref="RunId"/>) before the guest's prompt is submitted.</summary>
    public Guid? GuestThreadId { get; set; }

    /// <summary>The guest run, chosen before the prompt is submitted (the intent).</summary>
    public Guid? RunId { get; set; }

    /// <summary>The host thread has the turn's <c>guest.turn</c> entry.</summary>
    public bool TurnPosted { get; set; }

    /// <summary>The host thread has the turn's <c>guest.message</c> entry.</summary>
    public bool Ended { get; set; }
}

/// <summary>
/// <c>otomo.mention</c> (spec 23 §6.5, D66): one per user message that addresses guests. <c>start</c> creates or reuses each
/// guest's thread and queues the user's message there as a child run (D26); <c>collect</c> posts each guest's answer into the
/// host thread when its run ends; <c>finish</c> starts the deferred host run, if the host was mentioned too.
/// </summary>
public sealed class MentionTaskDefinition(ILogger<MentionTaskDefinition> log) : TaskDefinition<MentionState>, IMentionTaskStarter
{
    public const string Kind = "otomo.mention";

    /// <summary>The host conversation a guest gets: at most this many messages and characters, newest kept (spec 23 §6.5).</summary>
    public const int ExcerptMessages = 20;

    public const int ExcerptCharacters = 20_000;

    /// <summary>The error code of guest turns that ended because the mention task failed.</summary>
    public const string MentionFailed = "mention_failed";

    private const int SubmitAttempts = 5;
    private const int ThreadAttempts = 5;

    public override string Name => Kind;

    public override string InitialPhase => "start";

    public override IReadOnlyDictionary<string, PhaseHandler<MentionState>> Phases => new Dictionary<string, PhaseHandler<MentionState>>
    {
        ["start"] = StartAsync,
        ["collect"] = CollectAsync,
        ["finish"] = FinishAsync,
    };

    /// <summary>Starts the task in the router's commit; it belongs to the host thread, which cannot be deleted while it runs.</summary>
    public Guid Start(CommitBuilder tx, MentionTaskStart start)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(start);
        var state = new MentionState
        {
            HostThreadId = start.HostThreadId,
            HostAgentId = start.HostAgentId,
            MentionEntryId = start.MentionEntryId,
            HostRunId = start.HostRunId,
            UserId = start.UserId,
            Guests = [.. start.Guests.Select(g => new MentionGuest { AgentId = g })],
        };
        return tx.StartTask(this, state, new StartTaskOptions(ConversationId: start.HostThreadId));
    }

    /// <summary>A guest's prompt (D27): one per mention task and guest, at most 42 characters.</summary>
    public static string GuestRequestId(Guid taskId, int guest) => string.Create(CultureInfo.InvariantCulture, $"mention:{taskId:N}:{guest}");

    /// <summary>The <c>host.resume</c> submission, at most 45 characters.</summary>
    public static string HostRequestId(Guid taskId) => string.Create(CultureInfo.InvariantCulture, $"mention-host:{taskId:N}");

    /// <summary>The state doc (scope: host thread) that serializes creating one guest's thread for it.</summary>
    public static string GuestThreadDoc(Guid agentId) => string.Create(CultureInfo.InvariantCulture, $"mention.guest:{agentId:N}");

    private sealed record GuestThreadDocValue(Guid GuestThreadId);

    // ---------- start ----------

    private async Task<PhaseOutcome<MentionState>> StartAsync(TaskContext<MentionState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var hostThread = await store.GetThreadAsync(s.HostThreadId, ct);
        var hostAgent = await store.GetAgentAsync(s.HostAgentId, ct);
        var entries = await RunContextLoader.ReadEntriesAsync(storage, s.HostThreadId, 0, ct);
        var mention = entries.FirstOrDefault(e => e.Id == s.MentionEntryId);
        if (hostThread is null || hostAgent is null || mention is null)
        {
            // The host thread cannot be deleted while this task runs; this is a bug or a broken database.
            return PhaseOutcome<MentionState>.Fail(s, "host_thread_not_found", "The conversation of the mention does not exist.");
        }
        s.MentionSeq = mention.Seq;
        var message = EntryJson.Read<UserMessagePayload>(mention.Payload)
            ?? throw new InvalidOperationException("The mention entry is not a user message.");
        var guestRows = await store.GetThreadGuestsAsync(s.HostThreadId, ct);

        for (var i = 0; i < s.Guests.Count; i++)
        {
            var g = s.Guests[i];
            if (g.Ended || g.TurnPosted)
            {
                continue;
            }
            var agent = await store.GetAgentAsync(g.AgentId, ct);
            if (g.RunId is null)
            {
                if (agent is null || !agent.Enabled || agent.ArchivedAt is not null || agent.HarnessKind != HarnessKind.Native)
                {
                    // Disabled, archived or changed since the message was routed: the turn fails, no guest thread is made.
                    await EndGuestAsync(ctx, g, GuestTurnStatus.Failed, null, SubmissionErrors.AgentDisabled,
                        "The agent is disabled, archived or cannot be mentioned.", ct);
                    continue;
                }
                g.GuestThreadId = await EnsureGuestThreadAsync(ctx, agent, hostThread, hostAgent, ct);
                g.RunId = Guid.CreateVersion7(ctx.Time.GetUtcNow());
                // The intent: the guest thread and run ID are committed before the prompt is submitted.
                await ctx.CommitNowAsync(_ => { }, s, ct);
            }

            var row = guestRows.FirstOrDefault(r => r.AgentId == g.AgentId && r.GuestThreadId == g.GuestThreadId);
            var excerpt = await ExcerptAsync(store, entries, hostAgent, row?.LastContextSeq ?? 0, s.MentionSeq, ct);
            var payload = new ThreadSubmission
            {
                Text = message.Text,
                Attachments = message.Attachments,
                Mode = SubmissionMode.Queue,
                RunId = g.RunId.Value,
                UserId = s.UserId,
                ParentTaskId = ctx.TaskId,
                MentionContext = new MentionContextPayload(hostThread.Id, hostAgent.Id, hostAgent.Slug, hostAgent.Name, hostThread.Title, excerpt),
            }.ToJson();
            var result = await SubmitAsync(ctx, g.GuestThreadId!.Value,
                new SubmissionRequest(GuestRequestId(ctx.TaskId, i), SubmissionTypes.MentionPrompt, payload), ct);
            if (result.Status == SubmissionStatus.Rejected)
            {
                var code = result.Result?["code"]?.GetValue<string>() ?? "submission_rejected";
                var text = result.Result?["message"]?.GetValue<string>() ?? "The guest's thread rejected the message.";
                log.LogInformation("Guest {AgentId} of mention task {TaskId} was rejected: {Code}", g.AgentId, ctx.TaskId, code);
                await EndGuestAsync(ctx, g, GuestTurnStatus.Failed, null, code, text, ct);
                continue;
            }
            g.TurnPosted = true;
            var now = ctx.Time.GetUtcNow();
            await ctx.CommitNowAsync(tx =>
            {
                ThreadEvents.AppendEntry(tx, s.HostThreadId, EntryTypes.GuestTurn,
                    new GuestTurnPayload(g.AgentId, g.GuestThreadId!.Value, g.RunId!.Value, s.MentionSeq), null, now);
                ThreadEvents.EmitThreadUpdated(tx, hostThread, lastEntryAt: now);
            }, s, ct);
        }
        return Collect(s);
    }

    /// <summary>
    /// The guest's thread for this host thread (spec 23 §6.5 1): the <c>thread_guests</c> row's, unarchived if needed, or a new
    /// one. A state doc per guest makes racing tasks create one thread; the loser reads the winner's row back.
    /// </summary>
    private static async Task<Guid> EnsureGuestThreadAsync(
        TaskContext<MentionState> ctx, Agent guest, AgentThread hostThread, Agent hostAgent, CancellationToken ct)
    {
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var s = ctx.State;
        for (var attempt = 1; ; attempt++)
        {
            var row = (await store.GetThreadGuestsAsync(hostThread.Id, ct)).FirstOrDefault(r => r.AgentId == guest.Id);
            if (row is not null && await store.GetThreadAsync(row.GuestThreadId, ct) is { } existing)
            {
                if (existing.ArchivedAt is not null)
                {
                    var at = ctx.Time.GetUtcNow();
                    await ctx.CommitNowAsync(tx =>
                    {
                        tx.Project(new ThreadChanged(existing.Id, Archived: false, At: at));
                        ThreadEvents.EmitThreadUpdated(tx, existing);
                    }, null, ct);
                }
                return existing.Id;
            }
            var doc = await storage.GetStateDocAsync(hostThread.Id, GuestThreadDoc(guest.Id), ct);
            var now = ctx.Time.GetUtcNow();
            var thread = new AgentThread
            {
                Id = Guid.CreateVersion7(now),
                AgentId = guest.Id,
                Title = Cut($"With {hostAgent.Name}: {hostThread.Title}".TrimEnd(' ', ':'), 200),
                Origin = ThreadOrigin.Mention,
                ParentThreadId = hostThread.Id,
                CreatedAt = now,
            };
            try
            {
                await ctx.CommitNowAsync(tx =>
                {
                    tx.SetStateDoc(hostThread.Id, GuestThreadDoc(guest.Id), new GuestThreadDocValue(thread.Id), doc?.Version ?? 0);
                    tx.CreateConversation(thread.Id);
                    tx.Project(new ThreadCreated(thread.Id, guest.Id, thread.Title, ThreadOrigin.Mention, s.UserId, hostThread.Id));
                    tx.Project(new ThreadGuestAdded(hostThread.Id, guest.Id, thread.Id, now));
                    ThreadEvents.EmitThreadUpdated(tx, thread);
                }, null, ct);
                return thread.Id;
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < ThreadAttempts)
            {
                // Another mention of this guest in this thread made its thread at the same moment: use that one.
            }
        }
    }

    /// <summary>
    /// The host conversation since the guest's last turn (all of it on the first), before the mention: user messages, the
    /// host's answers and guests' answers, at most <see cref="ExcerptMessages"/> and <see cref="ExcerptCharacters"/>, newest kept.
    /// Tool calls, reasoning and notices are left out.
    /// </summary>
    internal static async Task<string> ExcerptAsync(
        IRuntimeStore store, IReadOnlyList<EntryRecord> entries, Agent host, long afterSeq, long beforeSeq, CancellationToken ct)
    {
        var slugs = new Dictionary<Guid, string> { [host.Id] = host.Slug };
        var lines = new List<string>();
        foreach (var entry in entries.Where(e => e.Seq > afterSeq && e.Seq < beforeSeq))
        {
            switch (entry.Type)
            {
                case EntryTypes.UserMessage when EntryJson.Read<UserMessagePayload>(entry.Payload) is { } user && user.Text.Length > 0:
                    lines.Add($"[user] {user.Text}");
                    break;
                case EntryTypes.AssistantMessage when EntryJson.Read<AssistantMessagePayload>(entry.Payload) is { } said && said.Text.Trim().Length > 0:
                    lines.Add($"[@{host.Slug}] {said.Text.Trim()}");
                    break;
                case EntryTypes.GuestMessage when EntryJson.Read<GuestMessagePayload>(entry.Payload) is { Status: GuestTurnStatus.Completed } answer
                    && answer.Text.Length > 0:
                    if (!slugs.TryGetValue(answer.GuestAgentId, out var slug))
                    {
                        slug = (await store.GetAgentAsync(answer.GuestAgentId, ct))?.Slug ?? "agent";
                        slugs[answer.GuestAgentId] = slug;
                    }
                    lines.Add($"[@{slug}] {answer.Text}");
                    break;
            }
        }
        var kept = new List<string>();
        var length = 0;
        foreach (var line in Enumerable.Reverse(lines).Take(ExcerptMessages))
        {
            if (length + line.Length > ExcerptCharacters)
            {
                if (kept.Count == 0)
                {
                    kept.Add(line[^ExcerptCharacters..]); // one long message: its end
                }
                break;
            }
            kept.Add(line);
            length += line.Length + 1;
        }
        kept.Reverse();
        return string.Join('\n', kept);
    }

    private static async Task<SubmitResult> SubmitAsync(TaskContext<MentionState> ctx, Guid threadId, SubmissionRequest request, CancellationToken ct)
    {
        var harness = ctx.Services.GetRequiredService<DurableHarness>();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await harness.SubmitAsync(threadId, request, ct);
            }
            catch (DurableCommitException ex) when (ex.Failure == CommitFailure.StateDocConflict && attempt < SubmitAttempts)
            {
                // The thread's active run changed its queue at the same moment; route again.
            }
        }
    }

    private static PhaseOutcome<MentionState> Collect(MentionState s)
    {
        var waits = s.Guests.Where(g => !g.Ended && g.RunId is not null)
            .SelectMany(g => new[] { new SignalWait(BuiltinSignals.Child, g.RunId!.Value.ToString()), QueuedRuns.RunEnded.Wait(g.RunId!.Value.ToString()) })
            .ToArray();
        return waits.Length == 0
            ? PhaseOutcome<MentionState>.Next("finish", s)
            : PhaseOutcome<MentionState>.Sleep("collect", s, null, waits);
    }

    // ---------- collect ----------

    private async Task<PhaseOutcome<MentionState>> CollectAsync(TaskContext<MentionState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        foreach (var g in s.Guests.Where(g => !g.Ended && g.RunId is not null))
        {
            if (await EndedStatusAsync(ctx, g, ct) is { } ended)
            {
                await EndGuestAsync(ctx, g, ended.Status, g.RunId, ended.Code, ended.Message, ct);
            }
        }
        return Collect(s);
    }

    private sealed record Ending(GuestTurnStatus Status, string? Code, string? Message);

    /// <summary>
    /// How a guest run ended, from its <c>Run</c> row (a failed run also completes its task, so the task alone cannot tell);
    /// null while it runs or waits in its thread's queue.
    /// </summary>
    private static async Task<Ending?> EndedStatusAsync(TaskContext<MentionState> ctx, MentionGuest g, CancellationToken ct)
    {
        var runId = g.RunId!.Value;
        var run = await ctx.Services.GetRequiredService<IRuntimeStore>().GetRunAsync(runId, ct);
        switch (run?.Status)
        {
            case RunStatus.Completed:
                return new Ending(GuestTurnStatus.Completed, null, null);
            case RunStatus.Cancelled:
                return new Ending(GuestTurnStatus.Cancelled, null, null);
            case RunStatus.Failed or RunStatus.Interrupted:
                return new Ending(GuestTurnStatus.Failed, run.ErrorCode ?? "run_failed", run.ErrorMessage ?? "The guest's run failed.");
        }
        var task = await ctx.Services.GetRequiredService<IDurableStorage>().GetTaskAsync(runId, ct);
        if (task is { } t && t.Status.IsTerminal())
        {
            return t.Status == DurableTaskStatus.Cancelled
                ? new Ending(GuestTurnStatus.Cancelled, null, null)
                : new Ending(GuestTurnStatus.Failed, "run_failed", "The guest's run failed.");
        }
        return task is null && ctx.ReadSignal(QueuedRuns.RunEnded, runId.ToString()) is not null
            ? new Ending(GuestTurnStatus.Cancelled, null, null)
            : null;
    }

    /// <summary>
    /// Ends one guest turn in one commit: the <c>guest.message</c> in the host thread, the guest row's turn and, for an answer,
    /// a <c>GuestReplied</c> notification (spec 23 §6.8).
    /// </summary>
    private static async Task EndGuestAsync(
        TaskContext<MentionState> ctx, MentionGuest g, GuestTurnStatus status, Guid? runId, string? code, string? error, CancellationToken ct)
    {
        var build = await EndGuestChangesAsync(ctx, g, status, runId, code, error, ct);
        g.Ended = true;
        await ctx.CommitNowAsync(build, ctx.State, ct);
    }

    private static async Task<Action<CommitBuilder>> EndGuestChangesAsync(
        TaskContext<MentionState> ctx, MentionGuest g, GuestTurnStatus status, Guid? runId, string? code, string? error, CancellationToken ct)
    {
        var s = ctx.State;
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var text = "";
        ArtifactRef[] artifacts = [];
        MessageImage[] images = [];
        if (runId is { } run && g.GuestThreadId is { } guestThreadId)
        {
            var guestEntries = (await RunContextLoader.ReadEntriesAsync(storage, guestThreadId, 0, ct)).Where(e => e.RunId == run).ToList();
            var answer = guestEntries.Where(e => e.Type == EntryTypes.AssistantMessage)
                .Select(e => EntryJson.Read<AssistantMessagePayload>(e.Payload))
                .LastOrDefault(m => !string.IsNullOrWhiteSpace(m?.Text));
            text = answer?.Text.Trim() ?? "";
            images = answer?.Images ?? [];
            artifacts = [.. guestEntries.Where(e => e.Type == EntryTypes.ArtifactPublished)
                .Select(e => EntryJson.Read<ArtifactPublishedPayload>(e.Payload))
                .OfType<ArtifactPublishedPayload>()
                .Select(a => new ArtifactRef(a.ArtifactId, a.ArtifactVersionId, a.Title, a.Kind))];
        }
        var truncated = text.Length > GuestMessagePayload.MaxText;
        if (truncated)
        {
            text = text[..GuestMessagePayload.MaxText];
        }
        var payload = new GuestMessagePayload(g.AgentId, g.GuestThreadId ?? Guid.Empty, runId, s.MentionSeq, status, text, truncated, artifacts,
            status == GuestTurnStatus.Failed ? new GuestTurnError(code ?? "run_failed", error ?? "The guest did not answer.") : null)
        {
            Images = images,
        };
        var hostThread = await store.GetThreadAsync(s.HostThreadId, ct);
        var guest = await store.GetAgentAsync(g.AgentId, ct);
        var now = ctx.Time.GetUtcNow();
        return tx =>
        {
            ThreadEvents.AppendEntry(tx, s.HostThreadId, EntryTypes.GuestMessage, payload, null, now);
            if (g.GuestThreadId is not null)
            {
                tx.Project(new GuestTurnEnded(s.HostThreadId, g.AgentId, now, s.MentionSeq));
            }
            if (hostThread is not null)
            {
                ThreadEvents.EmitThreadUpdated(tx, hostThread, lastEntryAt: now);
            }
            if (status == GuestTurnStatus.Completed)
            {
                var name = guest?.Name ?? "An agent";
                var title = hostThread is { Title.Length: > 0 } ? $"{name} answered in \"{hostThread.Title}\"" : $"{name} answered";
                NotificationCommits.Request(tx, NotificationKind.GuestReplied, title, Cut(text, 200), s.HostAgentId, s.HostThreadId, now);
            }
        };
    }

    // ---------- finish ----------

    private async Task<PhaseOutcome<MentionState>> FinishAsync(TaskContext<MentionState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (!s.Finalized && s.HostRunId is { } hostRunId)
        {
            var run = await ctx.Services.GetRequiredService<IRuntimeStore>().GetRunAsync(hostRunId, ct);
            if (run is { Status: RunStatus.Queued })
            {
                // Cancelled meanwhile: not started. Otherwise started now, or queued behind a run that is active by then.
                var payload = new ThreadSubmission
                {
                    RunId = hostRunId,
                    EntryId = s.MentionEntryId,
                    MentionTaskId = ctx.TaskId,
                    UserId = s.UserId,
                    Mode = SubmissionMode.Queue,
                }.ToJson();
                var result = await SubmitAsync(ctx, s.HostThreadId, new SubmissionRequest(HostRequestId(ctx.TaskId), SubmissionTypes.HostResume, payload), ct);
                if (result.Status == SubmissionStatus.Rejected)
                {
                    // Stopped meanwhile: a run that never starts must not stay queued.
                    log.LogInformation("The host run {RunId} of mention task {TaskId} did not start: {Result}", hostRunId, ctx.TaskId, result.Result?.ToJsonString());
                    await CancelDeferredRunAsync(ctx, hostRunId, ctx.Tx, ct);
                }
            }
        }
        s.Finalized = true;
        return PhaseOutcome<MentionState>.Complete(s);
    }

    // ---------- cancel / unexpected failure ----------

    /// <summary>
    /// Closes every guest turn without a <c>guest.message</c> (an answer that is there already is posted as it is) and cancels a
    /// deferred host run that has not started. On a failure the guest runs that still run are cancelled; on a cancel the harness
    /// cancels them as children, and queued ones are taken off their thread's queue.
    /// </summary>
    public override async ValueTask OnAbortAsync(TaskContext<MentionState> ctx, AbortReason reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var s = ctx.State;
        if (s.Finalized)
        {
            return;
        }
        var harness = ctx.Services.GetRequiredService<DurableHarness>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var message = reason == AbortReason.Cancelled ? "Stopped." : "The mention stopped because of an internal error in otomo.";
        foreach (var g in s.Guests.Where(g => !g.Ended))
        {
            if (g.RunId is { } runId && g.GuestThreadId is { } guestThreadId && g.TurnPosted)
            {
                if (await EndedStatusAsync(ctx, g, ct) is { } ended)
                {
                    (await EndGuestChangesAsync(ctx, g, ended.Status, runId, ended.Code, ended.Message, ct))(ctx.Tx);
                    g.Ended = true;
                    continue;
                }
                if (await storage.GetTaskAsync(runId, ct) is { } task)
                {
                    if (reason != AbortReason.Cancelled)
                    {
                        await harness.CancelTaskAsync(task.Id, message, ct);
                    }
                }
                else
                {
                    await QueuedRuns.CancelAsync(harness, storage, ctx.Time, guestThreadId, runId, g.AgentId, ct);
                }
            }
            var status = reason == AbortReason.Cancelled ? GuestTurnStatus.Cancelled : GuestTurnStatus.Failed;
            (await EndGuestChangesAsync(ctx, g, status, null, MentionFailed, message, ct))(ctx.Tx);
            g.Ended = true;
        }
        if (s.HostRunId is { } hostRunId)
        {
            await CancelDeferredRunAsync(ctx, hostRunId, ctx.Tx, ct);
        }
        s.Finalized = true;
    }

    /// <summary>Ends the deferred host run as cancelled when it is still queued and was never started.</summary>
    private static async Task CancelDeferredRunAsync(TaskContext<MentionState> ctx, Guid hostRunId, CommitBuilder tx, CancellationToken ct)
    {
        if (await ctx.Services.GetRequiredService<IRuntimeStore>().GetRunAsync(hostRunId, ct) is { Status: RunStatus.Queued } hostRun
            && await ctx.Services.GetRequiredService<IDurableStorage>().GetTaskAsync(hostRunId, ct) is null)
        {
            var now = ctx.Time.GetUtcNow();
            tx.Project(new RunFinished(hostRunId, RunStatus.Cancelled, now, null, null, 0, 0, 0, 0, 0));
            ThreadEvents.EmitRunStatus(tx, new RunStatusEventData(hostRunId, hostRun.ThreadId, hostRun.AgentId, RunStatus.Cancelled));
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
