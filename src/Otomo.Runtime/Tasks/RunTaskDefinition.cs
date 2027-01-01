using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.OpenUi;
using Otomo.Providers;
using Otomo.Providers.Pipeline;
using Otomo.Runtime.Artifacts;
using Otomo.Runtime.Context;
using Otomo.Runtime.Knowledge;
using Otomo.Runtime.Messages;
using Otomo.Runtime.Outputs;
using Otomo.Runtime.Projections;

namespace Otomo.Runtime.Tasks;

/// <summary>
/// <c>otomo.run</c> (spec 06 §6.1): one run of a native agent on a thread. <c>start</c> → <c>generate</c> (model call,
/// streamed into an <c>assistant.message</c>) → <c>tools</c> (child tool tasks, in the model's order) → <c>generate</c> ...
/// → <c>finish</c>. <c>compact</c> summarizes old history when the context gets too long.
/// </summary>
public sealed class RunTaskDefinition(ToolTaskDefinition toolTask, TitleTaskDefinition titleTask, ILogger<RunTaskDefinition> log)
    : TaskDefinition<RunState>
{
    public const string KindName = "otomo.run";

    /// <summary>Completed runs shorter than this notify only when they did not start from the user (spec 15 decides later).</summary>
    public static readonly TimeSpan NotifyCompletedAfter = RunFinalizer.NotifyCompletedAfter;

    public override string Name => KindName;

    public override string InitialPhase => "start";

    public override IReadOnlyDictionary<string, PhaseHandler<RunState>> Phases => field ??= RuntimeLogScope.Wrap(new Dictionary<string, PhaseHandler<RunState>>
    {
        ["start"] = StartAsync,
        ["generate"] = GenerateAsync,
        ["tools"] = ToolsAsync,
        ["compact"] = CompactAsync,
        ["finish"] = FinishAsync,
    }.ToDictionary(p => p.Key, p => Tracked(p.Value)), log, ScopeOf);

    /// <summary>Counts the run as active (<c>otomo.runs.active</c>) while its phases run in this process.</summary>
    private static PhaseHandler<RunState> Tracked(PhaseHandler<RunState> handler) => (ctx, ct) =>
    {
        if (!ctx.State.Finalized)
        {
            RuntimeTelemetry.MarkActive(ctx.State.RunId);
        }
        return handler(ctx, ct);
    };

    /// <summary>The log scope of the run's phases (spec 18 §5.1).</summary>
    internal static Dictionary<string, object?> ScopeOf(RunState s) => new()
    {
        [RuntimeLogScope.AgentId] = s.AgentId,
        [RuntimeLogScope.RunId] = s.RunId,
        [RuntimeLogScope.ThreadId] = s.ThreadId,
        [RuntimeLogScope.TraceId] = s.TraceId,
    };

    /// <summary>The state of a new run (also used for queued messages when they start).</summary>
    public static RunState NewState(
        Guid runId, Guid threadId, Guid agentId, Guid agentVersionId, Guid submissionId, RunOrigin origin, Guid? userId, Guid? parentRunId,
        Guid? jobRunId = null, Guid? outputTypeId = null) =>
        new()
        {
            RunId = runId,
            ThreadId = threadId,
            AgentId = agentId,
            AgentVersionId = agentVersionId,
            SubmissionId = submissionId,
            Origin = origin,
            UserId = userId,
            ParentRunId = parentRunId,
            JobRunId = jobRunId,
            OutputTypeId = outputTypeId,
        };

    /// <summary>A job's run is a child of its job run task (D26).</summary>
    public static StartTaskOptions StartOptions(Guid runId, Guid threadId, Guid? parentTaskId = null) =>
        new(TaskId: runId, ConversationId: threadId, ParentTaskId: parentTaskId);

    /// <summary>The agent version's config with the run's output type override applied (spec 16 §6.4).</summary>
    public static AgentConfig EffectiveConfig(AgentConfig config, Guid? outputTypeId)
    {
        ArgumentNullException.ThrowIfNull(config);
        return outputTypeId is null ? config : config with { OutputTypeId = outputTypeId };
    }

    // ---------- start ----------

    private async Task<PhaseOutcome<RunState>> StartAsync(TaskContext<RunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var started = ctx.Time.GetUtcNow();
        s.StartedAt ??= started;
        if (s.TraceId is null)
        {
            (s.TraceId, s.SpanId) = RuntimeTelemetry.StartRun(s.RunId, s.AgentId, s.ThreadId, s.Origin);
        }
        using var scope = log.BeginScope(new Dictionary<string, object?> { [RuntimeLogScope.TraceId] = s.TraceId });
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var agent = await store.GetAgentAsync(s.AgentId, ct);
        var version = agent is null ? null : await store.GetAgentVersionAsync(agent.CurrentVersionId, ct);
        if (version is null)
        {
            return FailRun(ctx, started, RunErrors.AgentNotFound, "The agent of this thread no longer exists.");
        }
        s.AgentVersionId = version.Id;
        var previous = await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.AgentVersion, ct) is { } doc ? EntryJson.Read<AgentVersionDoc>(doc.Value) : null;
        if (previous is not null && previous.AgentVersionId != version.Id)
        {
            ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Notice,
                new NoticePayload(NoticeLevel.Info, "agent_config_changed",
                    $"The agent's configuration changed since the last run (version {previous.Number} → {version.Number})."),
                s.RunId, started);
        }
        ctx.Tx.SetStateDoc(s.ThreadId, ThreadDocs.AgentVersion, new AgentVersionDoc(version.Id, version.Number));
        ctx.Tx.Project(new RunStarted(s.RunId, version.Id, started, s.TraceId));
        ThreadEvents.EmitRunStatus(ctx.Tx, new RunStatusEventData(s.RunId, s.ThreadId, s.AgentId, RunStatus.Running));
        if (await storage.GetConversationAsync(s.ThreadId, ct) is { } conversation)
        {
            s.ScanFromSeq = conversation.NextSeq - 1;
        }
        Track(ctx, started);
        return PhaseOutcome<RunState>.Next("generate", s);
    }

    // ---------- generate ----------

    private async Task<PhaseOutcome<RunState>> GenerateAsync(TaskContext<RunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var started = ctx.Time.GetUtcNow();
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        using var activity = RuntimeTelemetry.StartChild("otomo.step", s.TraceId, s.SpanId);
        activity?.SetTag("otomo.run.id", s.RunId.ToString());
        activity?.SetTag("otomo.step.index", s.StepIndex);

        // 1. A step that a crash or an error interrupted: seal its entry as aborted, mark the step failed.
        if (ctx.IsRerun || s.CurrentStepId is not null)
        {
            await SealAbandonedAsync(ctx, storage, ct);
        }

        var agent = await store.GetAgentAsync(s.AgentId, ct);
        var version = await store.GetAgentVersionAsync(s.AgentVersionId, ct);
        if (agent is null || version is null)
        {
            return FailRun(ctx, started, RunErrors.AgentNotFound, "The agent of this thread no longer exists.");
        }
        var config = EffectiveConfig(version.Config, s.OutputTypeId);

        // 2. Limits (§6.4).
        if (LimitExceeded(s, config.Limits) is { } limit)
        {
            return FailRun(ctx, started, limit.Code, limit.Message);
        }

        // 3. The model: [primary, ...fallbacks].
        var models = Models(config, await store.GetWorkspaceAsync(ct));
        if (models.Count == 0)
        {
            return FailRun(ctx, started, RunErrors.NoModel, "No model is selected for this agent and the workspace has no default model.");
        }
        if (s.ModelAttempt >= models.Count)
        {
            return FailRun(ctx, started, RunErrors.ProviderUnavailable, "No model of this agent is available right now.");
        }
        var model = models[s.ModelAttempt];
        activity?.SetTag("gen_ai.request.model", model.ModelId);

        // 4. Context; compact first when it is too long.
        var inbox = await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.Inbox, ct);
        var run = await ctx.Services.GetRequiredService<RunContextLoader>().LoadAsync(s, version, agent, model, ct);
        if (s.StartSeq is null && run.Entries.Count > 0)
        {
            // Committed with the step (or the compaction) below; a rerun before that picks it again.
            s.StartSeq = run.Entries.Max(e => e.Seq);
        }
        run = await KnowledgeAutoRetrieval.ApplyAsync(ctx, run, s.StepIndex, log, ct);
        var context = await ctx.Services.GetRequiredService<IContextBuilder>().BuildAsync(run, ct);
        var window = run.Model?.ContextWindow ?? 0;
        if (!s.CompactedInStep && (s.ForceCompact || (window > 0 && context.EstimatedTokens > (long)window * config.Context.CompactAtPercent / 100)))
        {
            Track(ctx, started);
            return PhaseOutcome<RunState>.Next("compact", s);
        }

        // 5. The step and its streaming assistant entry. The inbox is cleared with it: its messages are in the context now.
        var stepId = Guid.CreateVersion7(started);
        var initial = EntryJson.ToNode(new AssistantMessagePayload("", null, [], AssistantMessageState.Streaming, model, stepId));
        var entryId = Guid.Empty;
        var hasInbox = inbox is not null && (EntryJson.Read<InboxDoc>(inbox.Value)?.EntryIds.Count ?? 0) > 0;
        var writer = await ctx.BeginStreamingEntryAsync(EntryTypes.AssistantMessage, initial, s.RunId, (tx, entry) =>
        {
            entryId = entry.EntryId;
            tx.Project(new ThreadActivity(s.ThreadId, started));
            ThreadEvents.EmitEntryAppended(tx, s.ThreadId, entry, EntryTypes.AssistantMessage, initial, s.RunId, EntryState.Streaming, started);
            if (hasInbox)
            {
                tx.SetStateDoc(s.ThreadId, ThreadDocs.Inbox, new InboxDoc([]), inbox!.Version);
            }
        }, ct);
        s.CurrentStepId = stepId;
        s.StreamingEntrySeq = writer.Seq;
        await ctx.CommitNowAsync(tx => tx.Project(new RunStepStarted(stepId, s.RunId, s.StepIndex, model, started, writer.Seq)), s, ct);

        // 6. Stream the answer.
        var text = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<FunctionCallContent>();
        UsageDetails? usage = null;
        string? finishReason = null;
        MessageImage[] images = [];
        JsonNode Payload(AssistantMessageState state, ToolCallRef[] refs) => EntryJson.ToNode(new AssistantMessagePayload(
            text.ToString(), reasoning.Length > 0 ? reasoning.ToString() : null, refs, state, model, stepId)
        {
            Images = images,
        });
        try
        {
            var factory = ctx.Services.GetRequiredService<IModelClientFactory>();
            var client = await factory.GetChatClientAsync(model, new ModelCallContext(ModelPurpose.Chat, s.AgentId, s.RunId, stepId), ct);
            await foreach (var update in client.GetStreamingResponseAsync(context.Messages, context.Options, ct))
            {
                var changed = false;
                foreach (var content in update.Contents)
                {
                    switch (content)
                    {
                        case TextReasoningContent r when !string.IsNullOrEmpty(r.Text):
                            reasoning.Append(r.Text);
                            writer.OnDelta(new { reasoning = r.Text });
                            changed = true;
                            break;
                        case TextContent t when !string.IsNullOrEmpty(t.Text):
                            text.Append(t.Text);
                            writer.OnDelta(new { text = t.Text });
                            changed = true;
                            break;
                        case FunctionCallContent call:
                            writer.OnDelta(new { toolCall = new { index = calls.Count, id = call.CallId, name = call.Name } });
                            calls.Add(call);
                            break;
                        case UsageContent u:
                            usage = u.Details;
                            break;
                    }
                }
                if (update.FinishReason is { } reason)
                {
                    finishReason = reason.Value;
                }
                if (changed)
                {
                    writer.Update(Payload(AssistantMessageState.Streaming, []));
                }
            }
        }
        catch (ModelCallException ex)
        {
            await writer.DisposeAsync();
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Kind.ToString());
            activity?.SetTag("error.type", ex.Kind.ToString());
            return await OnModelErrorAsync(ctx, started, ex, models, entryId, writer.Seq, Payload(AssistantMessageState.Aborted, []), ct);
        }
        catch
        {
            await writer.DisposeAsync(); // the rerun (or OnAbortAsync on cancel) seals the entry
            throw;
        }
        await writer.DisposeAsync();

        // 7. Seal the entry, record usage, create the tool calls and start the first of them. Workspace images the answer
        // shows are copied first, because a sealed entry does not change (§9.1).
        if (config.Sandbox.Enabled && MessageImages.References(text.ToString()).Count > 0)
        {
            images = await ctx.MemoAsync(MessageImages.MemoKey(entryId.ToString(), text.ToString()),
                c => MessageImages.StoreAsync(ctx.Services, s.AgentId, text.ToString(), ctx.Time, log, c), ct);
        }
        var now = ctx.Time.GetUtcNow();
        var cost = usage is null ? 0 : UsageCost.ComputeMicroUsd(usage, run.Model) ?? 0;
        var redactor = ctx.Services.GetService<SessionSecrets.ISecretRedactor>();
        var stepCalls = calls.Select(c =>
        {
            var descriptor = run.Tools.Find(c.Name)?.Descriptor;
            var arguments = JsonSerializer.Serialize(c.Arguments ?? new Dictionary<string, object?>(), OtomoJson.Options);
            // A value the model echoes back is hidden in the entry, the tool call and what runs (spec 30 §6.6).
            arguments = redactor is null ? arguments : JsonSerializer.Serialize(redactor.Redact(s.ThreadId, JsonElement.Parse(arguments)), OtomoJson.Options);
            return (Call: new StepToolCall(Guid.CreateVersion7(now), Guid.CreateVersion7(now), c.CallId, c.Name, arguments,
                descriptor?.CanRunInParallel ?? false, Started: false), Source: descriptor?.Source ?? ToolSource.Builtin);
        }).ToList();
        var refs = stepCalls.Select(c => new ToolCallRef(c.Call.ToolCallId.ToString(), c.Call.Name, c.Call.ArgumentsJson)).ToArray();
        var final = Payload(AssistantMessageState.Complete, refs);
        ctx.Tx.UpdateStreamingEntry(s.ThreadId, writer.Seq, final, seal: true);
        ThreadEvents.EmitEntryUpdated(ctx.Tx, s.ThreadId, new EntryDto(entryId, writer.Seq, EntryTypes.AssistantMessage, EntryState.Sealed, s.RunId, started, EntryDto.ToElement(final)));
        ctx.Tx.Project(new RunStepCompleted(stepId, now, usage?.InputTokenCount ?? 0, usage?.OutputTokenCount ?? 0, usage?.CachedInputTokenCount ?? 0, cost, finishReason));
        foreach (var (call, source) in stepCalls)
        {
            ctx.Tx.Project(new ToolCallCreated(call.ToolCallId, call.ProviderCallId, s.RunId, stepId, call.Name, source,
                JsonElement.Parse(call.ArgumentsJson), call.TaskId));
            ThreadEvents.EmitToolCallStatus(ctx.Tx, s.ThreadId, new ToolCallStatusEventData(call.ToolCallId, s.RunId, ToolCallStatus.Pending));
        }
        activity?.SetTag("gen_ai.usage.input_tokens", usage?.InputTokenCount ?? 0);
        activity?.SetTag("gen_ai.usage.output_tokens", usage?.OutputTokenCount ?? 0);
        activity?.SetTag("gen_ai.response.finish_reasons", finishReason);
        activity?.SetTag("otomo.tool_calls", stepCalls.Count);
        s.InputTokens += usage?.InputTokenCount ?? 0;
        s.OutputTokens += usage?.OutputTokenCount ?? 0;
        s.CachedInputTokens += usage?.CachedInputTokenCount ?? 0;
        s.CostMicroUsd += cost;
        s.StepIndex++;
        s.CurrentStepId = null;
        s.StreamingEntrySeq = null;
        s.ScanFromSeq = writer.Seq;
        s.StepToolCalls = [.. stepCalls.Select(c => c.Call)];
        Track(ctx, started);
        if (s.StepToolCalls.Count == 0)
        {
            s.CompactedInStep = false;
            return PhaseOutcome<RunState>.Next("finish", s);
        }
        return StartNextTools(ctx);
    }

    private async Task<PhaseOutcome<RunState>> OnModelErrorAsync(
        TaskContext<RunState> ctx, DateTimeOffset started, ModelCallException ex, IReadOnlyList<ModelRef> models, Guid entryId, long seq, JsonNode aborted, CancellationToken ct)
    {
        var s = ctx.State;
        var now = ctx.Time.GetUtcNow();
        log.LogWarning("Model call of run {RunId} failed: {Kind} {Message}", s.RunId, ex.Kind, ex.Message);
        ctx.Tx.UpdateStreamingEntry(s.ThreadId, seq, aborted, seal: true);
        ThreadEvents.EmitEntryUpdated(ctx.Tx, s.ThreadId, new EntryDto(entryId, seq, EntryTypes.AssistantMessage, EntryState.Sealed, s.RunId, started, EntryDto.ToElement(aborted)));
        ctx.Tx.Project(new RunStepCompleted(s.CurrentStepId!.Value, now, 0, 0, 0, 0, "error"));
        s.StepIndex++;
        s.CurrentStepId = null;
        s.StreamingEntrySeq = null;
        s.ScanFromSeq = seq;
        switch (ex.Kind)
        {
            case ModelCallErrorKind.ContextTooLong when !s.CompactedInStep:
                s.ForceCompact = true;
                Track(ctx, started);
                return PhaseOutcome<RunState>.Next("compact", s);
            case ModelCallErrorKind.ContextTooLong:
                return FailRun(ctx, started, RunErrors.ContextTooLong,
                    "The conversation is too long for the model's context window, even after summarizing older messages.");
            case ModelCallErrorKind.RateLimited or ModelCallErrorKind.Unavailable or ModelCallErrorKind.QuotaExceeded when s.ModelAttempt + 1 < models.Count:
                var from = models[s.ModelAttempt];
                var to = models[s.ModelAttempt + 1];
                s.ModelAttempt++;
                ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Notice, new NoticePayload(NoticeLevel.Warning, "model_fallback",
                    $"{from.ModelId} {FallbackReason(ex.Kind)}; continuing with {to.ModelId}."),
                    s.RunId, now);
                Track(ctx, started);
                return PhaseOutcome<RunState>.Next("generate", s);
            case ModelCallErrorKind.RateLimited or ModelCallErrorKind.Unavailable:
                return FailRun(ctx, started, RunErrors.ProviderUnavailable, $"The model provider is unavailable: {ex.Message}", retryable: true);
            case ModelCallErrorKind.QuotaExceeded:
                return FailRun(ctx, started, RunErrors.ProviderQuotaExceeded, $"The model provider's budget or credits are used up: {ex.Message}");
            case ModelCallErrorKind.AuthFailed:
                return FailRun(ctx, started, RunErrors.ProviderAuthFailed,
                    "The model provider rejected the API key. Check the provider connection in Settings → Providers.");
            default:
                return FailRun(ctx, started, RunErrors.ModelError, $"The model call failed: {ex.Message}");
        }
    }

    private static string FallbackReason(ModelCallErrorKind kind) => kind switch
    {
        ModelCallErrorKind.RateLimited => "is rate limited",
        ModelCallErrorKind.QuotaExceeded => "has no budget or credits left",
        _ => "is unavailable",
    };

    // ---------- tools ----------

    private Task<PhaseOutcome<RunState>> ToolsAsync(TaskContext<RunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        foreach (var child in ctx.ChildResults)
        {
            if (child.Result?.Deserialize<ToolTaskResult>(ctx.Json) is { } result)
            {
                s.ActiveDuration += TimeSpan.FromMilliseconds(result.ActiveMs);
            }
        }
        if (s.StepToolCalls.Any(c => !c.Started))
        {
            return Task.FromResult(StartNextTools(ctx));
        }
        s.StepToolCalls = [];
        s.PendingToolTaskIds = [];
        s.CompactedInStep = false;
        return Task.FromResult(PhaseOutcome<RunState>.Next("generate", s));
    }

    /// <summary>Starts the next not-started call, or the next run of consecutive read-only, safe calls together.</summary>
    private PhaseOutcome<RunState> StartNextTools(TaskContext<RunState> ctx)
    {
        var s = ctx.State;
        var calls = s.StepToolCalls;
        var first = calls.FindIndex(c => !c.Started);
        var last = first;
        if (calls[first].Parallel)
        {
            while (last + 1 < calls.Count && calls[last + 1].Parallel)
            {
                last++;
            }
        }
        var started = new List<Guid>();
        for (var i = first; i <= last; i++)
        {
            var call = calls[i];
            ctx.Tx.StartChildTask(toolTask, new ToolTaskState
            {
                ToolCallId = call.ToolCallId,
                RunId = s.RunId,
                ThreadId = s.ThreadId,
                AgentId = s.AgentId,
                AgentVersionId = s.AgentVersionId,
                OutputTypeId = s.OutputTypeId,
                ToolName = call.Name,
                ArgumentsJson = call.ArgumentsJson,
                TraceId = s.TraceId,
                ParentSpanId = s.SpanId,
            }, new StartTaskOptions(TaskId: call.TaskId, ConversationId: s.ThreadId));
            calls[i] = call with { Started = true };
            started.Add(call.TaskId);
        }
        s.PendingToolTaskIds = [.. calls.Where(c => !c.Started).Select(c => c.TaskId)];
        return PhaseOutcome<RunState>.WaitForChildren("tools", s, [.. started]);
    }

    // ---------- compact ----------

    private async Task<PhaseOutcome<RunState>> CompactAsync(TaskContext<RunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var started = ctx.Time.GetUtcNow();
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        using var activity = RuntimeTelemetry.StartChild("otomo.compact", s.TraceId, s.SpanId);
        activity?.SetTag("otomo.run.id", s.RunId.ToString());
        var version = await store.GetAgentVersionAsync(s.AgentVersionId, ct);
        if (version is null)
        {
            return FailRun(ctx, started, RunErrors.AgentNotFound, "The agent of this thread no longer exists.");
        }
        var models = Models(version.Config, await store.GetWorkspaceAsync(ct));
        if (s.ModelAttempt >= models.Count)
        {
            return FailRun(ctx, started, RunErrors.NoModel, "No model is available to summarize the conversation.");
        }
        var loader = ctx.Services.GetRequiredService<RunContextLoader>();
        var (entries, previous) = await loader.ReadHistoryAsync(s.ThreadId, ct);
        var floor = await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.Compaction, ct) is { } doc
            ? EntryJson.Read<CompactionDoc>(doc.Value)?.ReplacesThroughSeq ?? 0
            : 0;
        var queue = await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.Queue, ct) is { } q ? EntryJson.Read<QueueDoc>(q.Value) : null;
        var queued = queue?.Items.Select(i => i.EntryId).ToHashSet() ?? [];
        var cut = CutSeq(entries.Where(e => !queued.Contains(e.Id)).ToList(), version.Config.Context.KeepRecentTurns);
        var old = entries.Where(e => e.Seq > floor && e.Seq <= cut && e.Type != EntryTypes.Compaction && !queued.Contains(e.Id)).ToList();
        s.CompactedInStep = true;
        if (old.Count == 0)
        {
            if (s.ForceCompact)
            {
                return FailRun(ctx, started, RunErrors.ContextTooLong,
                    "The conversation is too long for the model's context window, and there are no older messages to summarize.");
            }
            Track(ctx, started);
            return PhaseOutcome<RunState>.Next("generate", s);
        }

        string summary;
        try
        {
            var model = models[s.ModelAttempt];
            var transcript = RenderTranscript(previous?.Summary, old);
            summary = await ctx.MemoAsync($"compact:{cut}", async c =>
            {
                var factory = ctx.Services.GetRequiredService<IModelClientFactory>();
                var client = await factory.GetChatClientAsync(model, new ModelCallContext(ModelPurpose.Compaction, s.AgentId, s.RunId), c);
                var response = await client.GetResponseAsync(
                    [new ChatMessage(ChatRole.System, "You summarize conversations between a user and an AI agent."),
                     new ChatMessage(ChatRole.User, transcript + "\n\n---\n\n" + PromptTexts.Compaction)],
                    new ChatOptions(), c);
                return response.Text.Trim();
            }, ct);
        }
        catch (ModelCallException ex)
        {
            if (s.ForceCompact)
            {
                return FailRun(ctx, started, RunErrors.ContextTooLong, $"The conversation is too long and summarizing it failed: {ex.Message}");
            }
            log.LogWarning(ex, "Compaction of thread {ThreadId} failed; the run continues without it", s.ThreadId);
            Track(ctx, started);
            return PhaseOutcome<RunState>.Next("generate", s);
        }

        var entry = ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Compaction, new CompactionPayload(summary, cut), s.RunId, started);
        ctx.Tx.SetStateDoc(s.ThreadId, ThreadDocs.Compaction, new CompactionDoc(entry.EntryId, cut));
        s.ForceCompact = false;
        Track(ctx, started);
        return PhaseOutcome<RunState>.Next("generate", s);
    }

    /// <summary>Everything before the last <paramref name="keepTurns"/> user turns is summarized.</summary>
    public static long CutSeq(IReadOnlyList<EntryRecord> entries, int keepTurns)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var users = entries.Where(e => e.Type == EntryTypes.UserMessage).OrderBy(e => e.Seq).ToList();
        if (keepTurns <= 0)
        {
            return entries.Count == 0 ? 0 : entries.Max(e => e.Seq);
        }
        return users.Count > keepTurns ? users[^keepTurns].Seq - 1 : 0;
    }

    private static string RenderTranscript(string? previousSummary, IEnumerable<EntryRecord> entries)
    {
        const int MaxPart = 4000;
        static string Cut(string? text) => text is null ? "" : text.Length <= MaxPart ? text : text[..MaxPart] + " [...]";
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(previousSummary))
        {
            sb.Append("[Summary of the conversation before this]\n").Append(previousSummary).Append("\n\n");
        }
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            switch (e.Type)
            {
                case EntryTypes.UserMessage when EntryJson.Read<UserMessagePayload>(e.Payload) is { } u:
                    sb.Append("[User] ").Append(Cut(u.Text));
                    foreach (var a in u.Attachments)
                    {
                        sb.Append(" [attachment: ").Append(a.FileName).Append(']');
                    }
                    sb.Append("\n\n");
                    break;
                case EntryTypes.AssistantMessage when EntryJson.Read<AssistantMessagePayload>(e.Payload) is { } m:
                    if (!string.IsNullOrWhiteSpace(m.Text))
                    {
                        sb.Append("[Assistant] ").Append(Cut(m.Text)).Append("\n\n");
                    }
                    foreach (var call in m.ToolCalls)
                    {
                        names[call.ToolCallId] = call.Name;
                        sb.Append("[Assistant called ").Append(call.Name).Append("] ").Append(Cut(call.ArgumentsJson)).Append("\n\n");
                    }
                    break;
                case EntryTypes.ToolResult when EntryJson.Read<ToolResultPayload>(e.Payload) is { } r:
                    sb.Append("[Result of ").Append(names.GetValueOrDefault(r.ToolCallId, "tool")).Append("] ")
                        .Append(Cut(ContextBuilder.RenderToolResult(r, MaxPart))).Append("\n\n");
                    break;
                case EntryTypes.Notice when EntryJson.Read<NoticePayload>(e.Payload) is { } n:
                    sb.Append("[otomo] ").Append(n.Text).Append("\n\n");
                    break;
            }
        }
        return sb.ToString().TrimEnd();
    }

    // ---------- finish ----------

    private async Task<PhaseOutcome<RunState>> FinishAsync(TaskContext<RunState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var now = ctx.Time.GetUtcNow();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var outcome = s.Outcome ?? new RunOutcome(RunStatus.Completed);

        // A steering message that arrived after the last model call: answer it in this run.
        var inbox = await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.Inbox, ct);
        if (outcome.Status == RunStatus.Completed && inbox is not null && (EntryJson.Read<InboxDoc>(inbox.Value)?.EntryIds.Count ?? 0) > 0)
        {
            return PhaseOutcome<RunState>.Next("generate", s);
        }

        // Invalid openui blocks in the final answer (spec 27 §6.5): feedback and another model call while repairs are left.
        if (outcome.Status == RunStatus.Completed && await CheckUiAsync(ctx, storage, now, ct))
        {
            Track(ctx, now);
            return PhaseOutcome<RunState>.Next("generate", s);
        }

        // The output type's checks (spec 14 §5.2): feedback and another model call while retries are left.
        if (outcome.Status == RunStatus.Completed && await CheckOutputAsync(ctx, storage, now, ct))
        {
            Track(ctx, now);
            return PhaseOutcome<RunState>.Next("generate", s);
        }
        // Written with the expected version, so a message steered or queued concurrently makes this commit retry.
        ctx.Tx.SetStateDoc(s.ThreadId, ThreadDocs.Inbox, new InboxDoc([]), inbox?.Version ?? 0);

        await FinalizeAsync(ctx, outcome, now, ct);
        var thread = await ctx.Services.GetRequiredService<IRuntimeStore>().GetThreadAsync(s.ThreadId, ct);
        if (outcome.Status == RunStatus.Completed && thread is not null && string.IsNullOrEmpty(thread.Title)
            && await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.TitleRequested, ct) is null)
        {
            ctx.Tx.StartTask(titleTask, new TitleState { ThreadId = s.ThreadId, AgentId = s.AgentId }, new StartTaskOptions(ConversationId: s.ThreadId, Priority: 200));
            ctx.Tx.SetStateDoc(s.ThreadId, ThreadDocs.TitleRequested, true, expectedVersion: 0);
        }
        // Failed runs end as completed tasks too: the run row carries the failure (§9.1).
        return PhaseOutcome<RunState>.Complete(s, JsonSerializer.SerializeToNode(new { status = outcome.Status, errorCode = outcome.ErrorCode }, ctx.Json));
    }

    /// <summary>
    /// Validates the <c>openui</c> blocks of the run's final answer when the agent has <c>Ui.Inline</c> (spec 27 §6.5). Returns
    /// true when the model gets a <c>ui_invalid</c> notice with the feedback and another turn; when the repairs are used up the
    /// run completes and the blocks render with their errors. Validation is deterministic, so a rerun decides the same.
    /// </summary>
    private static async Task<bool> CheckUiAsync(TaskContext<RunState> ctx, IDurableStorage storage, DateTimeOffset now, CancellationToken ct)
    {
        var s = ctx.State;
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var config = (await store.GetAgentVersionAsync(s.AgentVersionId, ct))?.Config is { } stored ? EffectiveConfig(stored, s.OutputTypeId) : null;
        if (config is not { Ui.Inline: true } || s.UiRepairAttempts >= Math.Clamp(config.Ui.MaxRepairs, 0, UiSettings.MaxRepairsLimit))
        {
            return false;
        }
        // An openui output type checks its block itself, with its own retries (spec 27 §6.5).
        if (config.OutputTypeId is { } outputTypeId && (await store.GetOutputTypeAsync(outputTypeId, ct))?.Kind == OutputKind.OpenUi)
        {
            return false;
        }
        var entries = await RunContextLoader.ReadEntriesAsync(storage, s.ThreadId, 0, ct);
        var final = entries.LastOrDefault(e => e.RunId == s.RunId && e.Type == EntryTypes.AssistantMessage) is { } entry
            ? EntryJson.Read<AssistantMessagePayload>(entry.Payload)
            : null;
        if (final is null || final.ToolCalls.Length > 0 || string.IsNullOrEmpty(final.Text))
        {
            return false;
        }
        var validator = ctx.Services.GetService<IOpenUiValidator>() ?? new OpenUiValidator();
        var errors = OpenUiFences.Extract(final.Text)
            .SelectMany(block => validator.Validate(block.Program, OpenUiContext.Message).Errors.Select(e => (block.Index, e)))
            .Where(e => e.e.IsError)
            .ToList();
        if (errors.Count == 0)
        {
            return false;
        }
        s.UiRepairAttempts++;
        var feedback = "Your answer has interactive UI that cannot be shown. Fix it and answer again.\n" + OpenUiFeedback.Format(errors);
        ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Notice, new NoticePayload(NoticeLevel.Warning, "ui_invalid", feedback), s.RunId, now);
        return true;
    }

    /// <summary>
    /// Validates the run's output against the agent's output type (spec 14 §5.2, spec 06 §6.1). Returns true when the model
    /// gets feedback and another turn. When the retries are used up, the run completes with a warning notice. A Message
    /// output that passes is published as an artifact with <see cref="OutputValidation.AutoPublishMessage"/>: a new
    /// version of the thread's latest artifact of this output type, or a new artifact.
    /// </summary>
    private static async Task<bool> CheckOutputAsync(TaskContext<RunState> ctx, IDurableStorage storage, DateTimeOffset now, CancellationToken ct)
    {
        var s = ctx.State;
        var services = ctx.Services;
        var store = services.GetRequiredService<IRuntimeStore>();
        var config = (await store.GetAgentVersionAsync(s.AgentVersionId, ct))?.Config is { } stored ? EffectiveConfig(stored, s.OutputTypeId) : null;
        if (config?.OutputTypeId is not { } outputTypeId || await store.GetOutputTypeAsync(outputTypeId, ct) is not { } type
            || services.GetService<IOutputValidator>() is not { } validator)
        {
            return false;
        }
        var artifacts = services.GetService<IArtifactStore>();
        var entries = await RunContextLoader.ReadEntriesAsync(storage, s.ThreadId, 0, ct);
        var finalText = entries.Where(e => e.RunId == s.RunId && e.Type == EntryTypes.AssistantMessage)
            .Select(e => EntryJson.Read<AssistantMessagePayload>(e.Payload)?.Text).LastOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? "";
        var published = artifacts is null ? [] : await artifacts.GetPublishedByRunAsync(s.RunId, ct);
        var result = await validator.ValidateAsync(new OutputValidationContext(type, finalText, published), ct);
        if (!result.Ok)
        {
            var feedback = result.Feedback ?? "The output does not match the output type.";
            if (s.OutputValidationAttempts < Math.Clamp(type.Validation.MaxRetries, 0, 5))
            {
                s.OutputValidationAttempts++;
                ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Notice, new NoticePayload(NoticeLevel.Warning, "output_invalid", feedback), s.RunId, now);
                return true;
            }
            ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Notice, new NoticePayload(NoticeLevel.Warning, "output_invalid_final",
                $"The output did not pass the checks of the output type \"{type.Name}\" after {s.OutputValidationAttempts + 1} attempt(s). Last check: {feedback}"), s.RunId, now);
            return false;
        }
        if (type.Validation.Delivery == OutputDelivery.Message && type.Validation.AutoPublishMessage && result.Output is { } output && artifacts is not null)
        {
            await AutoPublishAsync(ctx, artifacts, type, output, now, ct);
        }
        return false;
    }

    private static async Task AutoPublishAsync(
        TaskContext<RunState> ctx, IArtifactStore artifacts, OutputType type, ExtractedOutput output, DateTimeOffset now, CancellationToken ct)
    {
        var s = ctx.State;
        var existing = await artifacts.FindLatestInThreadAsync(s.ThreadId, type.Id, ct);
        if (existing is not null && (existing.Kind != output.Kind || existing.AgentId != s.AgentId))
        {
            existing = null;
        }
        var thread = await ctx.Services.GetRequiredService<IRuntimeStore>().GetThreadAsync(s.ThreadId, ct);
        var title = existing?.Title ?? AutoTitle(output, thread?.Title, type.Name);
        var request = new PublishRequest(title, output.Kind, [], output.Content, output.FileName, existing?.Id, null);
        var options = ctx.Services.GetRequiredService<IOptions<ArtifactOptions>>().Value;
        var blobs = ctx.Services.GetRequiredService<IBlobStore>();
        PreparedVersion prepared;
        try
        {
            prepared = await ctx.MemoAsync("output:publish", c => ArtifactPublisher.PrepareAsync(request, existing,
                _ => throw new OtomoException("sandbox_unavailable", "Auto-publish needs no sandbox."), blobs, options, c, autoPublished: true), ct);
        }
        catch (OtomoException ex)
        {
            ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Notice,
                new NoticePayload(NoticeLevel.Warning, "output_publish_failed", $"The output could not be saved as an artifact ({ex.ErrorCode})."), s.RunId, now);
            return;
        }
        ArtifactPublisher.Commit(ctx.Tx, prepared, new PublishContext(s.AgentId, s.ThreadId, s.RunId, type.Id), (existing?.LatestVersionNumber ?? 0) + 1, now);
    }

    /// <summary>The title of an auto-published artifact: the markdown's first heading, else the thread's title, else the output type's name.</summary>
    internal static string AutoTitle(ExtractedOutput output, string? threadTitle, string typeName)
    {
        ArgumentNullException.ThrowIfNull(output);
        string? title = null;
        if (output.Kind == OutputKind.Markdown)
        {
            title = output.Content.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal))?[2..].Trim();
        }
        title = !string.IsNullOrWhiteSpace(title) ? title : !string.IsNullOrWhiteSpace(threadTitle) ? threadTitle : typeName;
        return title.Length > ArtifactPublisher.MaxTitleLength ? title[..ArtifactPublisher.MaxTitleLength] : title;
    }

    /// <summary>
    /// Ends the run in the context's commit: run row, active-run doc, the next queued message, events and notifications.
    /// </summary>
    private static async Task FinalizeAsync(TaskContext<RunState> ctx, RunOutcome outcome, DateTimeOffset now, CancellationToken ct)
    {
        var s = ctx.State;
        await RunFinalizer.FinalizeAsync(ctx.Tx, ctx.Services,
            new RunTotals(s.RunId, s.ThreadId, s.AgentId, s.AgentVersionId, s.Origin, s.StartedAt, s.ActiveDuration, s.StepIndex,
                s.InputTokens, s.OutputTokens, s.CachedInputTokens, s.CostMicroUsd),
            outcome, now, ct);
        s.Finalized = true;
    }

    // ---------- cancel / unexpected failure ----------

    public override async ValueTask OnAbortAsync(TaskContext<RunState> ctx, AbortReason reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var s = ctx.State;
        if (s.Finalized)
        {
            return;
        }
        using var scope = RuntimeLogScope.Begin(log, ctx, ScopeOf);
        var now = ctx.Time.GetUtcNow();
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        SealOpen(ctx.Tx, s, await OpenEntriesAsync(ctx, storage, ct), now);
        if (s.CurrentStepId is { } step)
        {
            ctx.Tx.Project(new RunStepCompleted(step, now, 0, 0, 0, 0, reason == AbortReason.Cancelled ? "cancelled" : "error"));
            s.StepIndex++;
            s.CurrentStepId = null;
        }
        // Calls that never started get a cancelled result, so the history stays well-formed; started ones end with their tasks.
        foreach (var call in s.StepToolCalls.Where(c => !c.Started))
        {
            var payload = new ToolResultPayload(call.ToolCallId.ToString(), ToolResultStatus.Cancelled,
                [ToolContent.FromText("The tool call was cancelled before it started.")], false);
            var entry = ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.ToolResult, payload, s.RunId, now);
            var id = call.ToolCallId;
            ctx.Tx.Project(seqs => new ToolCallChanged(id, ToolCallStatus.Cancelled, now, null, seqs.Of(entry)));
            ThreadEvents.EmitToolCallStatus(ctx.Tx, s.ThreadId, new ToolCallStatusEventData(id, s.RunId, ToolCallStatus.Cancelled));
        }
        s.StepToolCalls = [];
        s.PendingToolTaskIds = [];
        RunOutcome outcome;
        if (reason == AbortReason.Cancelled)
        {
            outcome = new RunOutcome(RunStatus.Cancelled);
        }
        else
        {
            const string message = "The run stopped because of an internal error in otomo.";
            ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Error, new ErrorPayload("internal_error", message, true), s.RunId, now);
            outcome = new RunOutcome(RunStatus.Failed, "internal_error", message);
        }
        ctx.Tx.DeleteStateDoc(s.ThreadId, ThreadDocs.Inbox);
        await FinalizeAsync(ctx, outcome, now, ct);
    }

    // ---------- helpers ----------

    private PhaseOutcome<RunState> FailRun(TaskContext<RunState> ctx, DateTimeOffset started, string code, string message, bool retryable = false)
    {
        var s = ctx.State;
        ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.Error, new ErrorPayload(code, message, retryable), s.RunId, ctx.Time.GetUtcNow());
        s.Outcome = new RunOutcome(RunStatus.Failed, code, message);
        Track(ctx, started);
        log.LogInformation("Run {RunId} failed: {Code}", s.RunId, code);
        return PhaseOutcome<RunState>.Next("finish", s);
    }

    private static void Track(TaskContext<RunState> ctx, DateTimeOffset started) =>
        ctx.State.ActiveDuration += ctx.Time.GetUtcNow() - started;

    public static IReadOnlyList<ModelRef> Models(AgentConfig config, Workspace? workspace)
    {
        ArgumentNullException.ThrowIfNull(config);
        var primary = config.Model.Primary ?? workspace?.Settings.DefaultModel;
        return [.. (primary is null ? config.Model.Fallbacks : [primary, .. config.Model.Fallbacks]).Distinct()];
    }

    public static (string Code, string Message)? LimitExceeded(RunState s, RunLimits limits)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(limits);
        if (s.StepIndex >= limits.MaxSteps)
        {
            return (RunErrors.StepLimit, string.Create(CultureInfo.InvariantCulture,
                $"The run stopped after {limits.MaxSteps} steps, the agent's step limit. Raise \"Max steps\" in the agent's limits to allow longer runs."));
        }
        if (s.ActiveDuration > TimeSpan.FromMinutes(limits.MaxDurationMinutes))
        {
            return (RunErrors.DurationLimit, string.Create(CultureInfo.InvariantCulture,
                $"The run stopped after {limits.MaxDurationMinutes} minutes, the agent's time limit. Raise \"Max duration\" in the agent's limits to allow longer runs."));
        }
        if (limits.MaxCostUsd is { } max && s.CostMicroUsd > UsageCost.ToMicroUsd(max))
        {
            return (RunErrors.CostLimit, string.Create(CultureInfo.InvariantCulture,
                $"The run stopped after spending more than ${max:0.##}, the agent's cost limit. Raise \"Max cost\" in the agent's limits to allow more."));
        }
        return null;
    }

    private static async Task SealAbandonedAsync(TaskContext<RunState> ctx, IDurableStorage storage, CancellationToken ct)
    {
        var s = ctx.State;
        var open = await OpenEntriesAsync(ctx, storage, ct);
        if (open.Count == 0 && s.CurrentStepId is null)
        {
            return;
        }
        var now = ctx.Time.GetUtcNow();
        var step = s.CurrentStepId;
        if (step is not null)
        {
            s.StepIndex++;
        }
        s.CurrentStepId = null;
        s.StreamingEntrySeq = null;
        await ctx.CommitNowAsync(tx =>
        {
            SealOpen(tx, s, open, now);
            if (step is { } id)
            {
                tx.Project(new RunStepCompleted(id, now, 0, 0, 0, 0, RunErrors.Interrupted));
            }
        }, s, ct);
    }

    /// <summary>Streaming entries this task appended and never sealed.</summary>
    private static async Task<List<EntryRecord>> OpenEntriesAsync(TaskContext<RunState> ctx, IDurableStorage storage, CancellationToken ct)
    {
        var entries = await RunContextLoader.ReadEntriesAsync(storage, ctx.State.ThreadId, Math.Max(0, ctx.State.ScanFromSeq), ct);
        return [.. entries.Where(e => e.State == EntryState.Streaming && e.TaskId == ctx.TaskId)];
    }

    /// <summary>Seals entries as <c>Aborted</c>, keeping the text streamed so far.</summary>
    private static void SealOpen(CommitBuilder tx, RunState s, IEnumerable<EntryRecord> entries, DateTimeOffset now)
    {
        foreach (var entry in entries)
        {
            JsonNode payload = entry.Type == EntryTypes.AssistantMessage && EntryJson.Read<AssistantMessagePayload>(entry.Payload) is { } message
                ? EntryJson.ToNode(message with { State = AssistantMessageState.Aborted })
                : entry.Payload.DeepClone();
            tx.UpdateStreamingEntry(s.ThreadId, entry.Seq, payload, seal: true);
            ThreadEvents.EmitEntryUpdated(tx, s.ThreadId, new EntryDto(entry.Id, entry.Seq, entry.Type, EntryState.Sealed, entry.RunId, entry.CreatedAt, EntryDto.ToElement(payload)));
        }
    }
}

/// <summary><c>notification.created</c> data (spec 03 §5.7, <c>NotificationDto</c>).</summary>
public sealed record NotificationEventData(Guid Id, NotificationKind Kind, string Title, string Body, string Route, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);
