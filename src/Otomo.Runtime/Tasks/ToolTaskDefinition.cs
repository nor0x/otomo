using System.Text.Json;
using Json.Schema;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.Projections;
using Otomo.Runtime.Skills;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Sandbox;

namespace Otomo.Runtime.Tasks;

/// <summary>Durable state of a <see cref="ToolTaskDefinition"/> (spec 06 §4).</summary>
public sealed class ToolTaskState
{
    public Guid ToolCallId { get; set; }
    public Guid RunId { get; set; }
    public string ToolName { get; set; } = "";
    public string ArgumentsJson { get; set; } = "{}";

    /// <summary>The execution intent is committed: a rerun follows the tool's replay rule.</summary>
    public bool ExecutionStarted { get; set; }

    public Guid? ApprovalRequestId { get; set; }

    /// <summary>The question a sleeping tool (e.g. <c>ask_user</c>) waits on; cancelled with the tool call.</summary>
    public Guid? InputRequestId { get; set; }

    // ---- beyond spec 06 §4 (see §9.1) ----

    public Guid ThreadId { get; set; }
    public Guid AgentId { get; set; }
    public Guid AgentVersionId { get; set; }

    /// <summary>The run's output type override (a job's, spec 16 §6.4).</summary>
    public Guid? OutputTypeId { get; set; }

    /// <summary>What a sleeping tool asked to keep until it wakes.</summary>
    public JsonElement? SleepData { get; set; }

    public long ActiveMs { get; set; }

    /// <summary>The result is committed; <c>OnAbortAsync</c> has nothing left to do.</summary>
    public bool Done { get; set; }

    /// <summary>The run's trace and root span (spec 18): the tool's span is their child.</summary>
    public string? TraceId { get; set; }

    public string? ParentSpanId { get; set; }
}

/// <summary>
/// <c>otomo.tool</c> (spec 06 §6.2): one tool call. <c>gate</c> asks the approval gate and, when the user must decide,
/// creates an approval request and sleeps; <c>decide</c> reads the answer (spec 15 §6.3, §6.4); <c>execute</c> runs the
/// tool with replay rules, argument validation and a timeout, <c>resume</c> finishes a sleeping tool. The result becomes
/// a <c>tool.result</c> entry.
/// </summary>
public sealed class ToolTaskDefinition(IOptions<RuntimeOptions> options, ILogger<ToolTaskDefinition> log) : TaskDefinition<ToolTaskState>
{
    public const string KindName = "otomo.tool";
    public const int PreviewChars = 500;

    public const string InterruptedMessage =
        "The tool call was interrupted by a server restart; its effects are unknown. Check the state before retrying.";

    public override string Name => KindName;

    public override string InitialPhase => "gate";

    public override IReadOnlyDictionary<string, PhaseHandler<ToolTaskState>> Phases => field ??= RuntimeLogScope.Wrap(new Dictionary<string, PhaseHandler<ToolTaskState>>
    {
        ["gate"] = GateAsync,
        ["decide"] = DecideAsync,
        ["execute"] = ExecuteAsync,
        ["resume"] = ResumeAsync,
    }, log, ScopeOf);

    /// <summary>The log scope of the tool call's phases (spec 18 §5.1).</summary>
    internal static Dictionary<string, object?> ScopeOf(ToolTaskState s) => new()
    {
        [RuntimeLogScope.AgentId] = s.AgentId,
        [RuntimeLogScope.RunId] = s.RunId,
        [RuntimeLogScope.ThreadId] = s.ThreadId,
        [RuntimeLogScope.ToolCallId] = s.ToolCallId,
        [RuntimeLogScope.TraceId] = s.TraceId,
    };

    // ---------- gate ----------

    private async Task<PhaseOutcome<ToolTaskState>> GateAsync(TaskContext<ToolTaskState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var (config, tool) = await ResolveAsync(ctx, ct);
        if (tool is null || config is null)
        {
            return PhaseOutcome<ToolTaskState>.Next("execute", s); // execute reports tool_not_available
        }
        var gate = ctx.Services.GetRequiredService<IApprovalGate>();
        var arguments = ParseArguments(s.ArgumentsJson);
        if (tool is IApprovalRefusal refusal && await refusal.RefuseAsync(Invocation(ctx, config, arguments), ct) is { } refused)
        {
            return Finish(ctx, refused);
        }
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var threadAllow = await storage.GetStateDocAsync(s.ThreadId, ThreadDocs.Approvals, ct) is { } doc ? EntryJson.Read<ThreadApprovalsDoc>(doc.Value) : null;
        var approval = new ApprovalContext(s.AgentId, s.ThreadId, s.RunId, config, tool.Descriptor, arguments, new CallerIdentity.Agent(s.AgentId))
        {
            ThreadAllow = threadAllow?.Allow ?? [],
            // Only a workspace-control tool can waive its approval, and only for itself (D71).
            Exemption = tool is IApprovalExemption exemption && tool.Descriptor.Source == ToolSource.Workspace
                ? await exemption.ExemptAsync(Invocation(ctx, config, arguments), ct)
                : null,
        };
        var decision = await gate.EvaluateAsync(approval, ct);
        switch (decision)
        {
            case GateDecision.Allow:
                return PhaseOutcome<ToolTaskState>.Next("execute", s);
            case GateDecision.Deny deny:
                return Finish(ctx, new ToolResult(ToolResultStatus.Denied, [ToolContent.FromText("The call was denied: " + deny.Reason)]));
        }

        // Ask the user (spec 15 §6.3): the approval shows the exact arguments that run when it is approved.
        var now = ctx.Time.GetUtcNow();
        var descriptor = tool.Descriptor;
        var key = descriptor.KeyOf(arguments);
        var timeout = config.Approval.TimeoutMinutes;
        var expires = timeout > 0 ? now.AddMinutes(timeout) : (DateTimeOffset?)null;
        var agent = await ctx.Services.GetRequiredService<IRuntimeStore>().GetAgentAsync(s.AgentId, ct);
        var summary = tool is IApprovalSummary describer ? await describer.SummarizeAsync(Invocation(ctx, config, arguments), ct) : null;
        var preview = tool is IApprovalPreview previewer ? await previewer.PreviewAsync(Invocation(ctx, config, arguments), ct) : null;
        var payload = new ApprovalPayload
        {
            ToolName = descriptor.Name,
            ToolSource = descriptor.Source,
            Arguments = arguments,
            ApprovalKey = key,
            Risk = descriptor.Risk.ToString(),
            Reason = decision.Reason,
            Summary = summary,
            Preview = preview,
            // Tools that always ask cannot be remembered (spec 15 §6.1 rule 2).
            RememberPatterns = descriptor.AlwaysAsk || descriptor.Source == ToolSource.Workspace
                ? []
                : [.. ApprovalMatcher.ExactPatterns(descriptor.Name, key, descriptor.KeyKind)],
            SessionSecrets = SessionSecretsReferenced(ctx, descriptor, key),
            AgentSecrets = await AgentSecretsReferencedAsync(ctx, descriptor, key, ct),
        };
        var requestId = InputRequestCommits.Create(ctx.Tx, new InputRequestDraft(
            s.AgentId, agent?.Name ?? "The agent", s.ThreadId, s.RunId, s.ToolCallId, InputRequestKind.Approval, payload, expires, ctx.TaskId), now);
        ctx.Tx.Project(new ToolCallChanged(s.ToolCallId, ToolCallStatus.AwaitingApproval, now));
        ThreadEvents.EmitToolCallStatus(ctx.Tx, s.ThreadId, new ToolCallStatusEventData(s.ToolCallId, s.RunId, ToolCallStatus.AwaitingApproval));
        s.ApprovalRequestId = requestId;
        return PhaseOutcome<ToolTaskState>.Sleep("decide", s, expires, [new SignalWait(InputSignals.Answer.Name, requestId.ToString())]);
    }

    /// <summary>The thread's session secrets for the agent that a <c>shell</c> command references (spec 30 §6.3).</summary>
    private static string[] SessionSecretsReferenced(TaskContext<ToolTaskState> ctx, ToolDescriptor descriptor, string? command)
    {
        if (descriptor.Name != Tools.Builtin.BuiltinTools.Shell || command is null
            || ctx.Services.GetService<SessionSecrets.ISessionSecretStore>() is not { } store)
        {
            return [];
        }
        var names = store.List(ctx.State.ThreadId, ctx.State.AgentId).Select(i => i.Name);
        return [.. SessionSecrets.SessionSecretNames.ReferencedIn(command, names)];
    }

    /// <summary>The agent's secret variables a <c>shell</c> command references and no session secret overrides (spec 32 §6.3).</summary>
    private static async Task<string[]> AgentSecretsReferencedAsync(TaskContext<ToolTaskState> ctx, ToolDescriptor descriptor, string? command, CancellationToken ct)
    {
        if (descriptor.Name != Tools.Builtin.BuiltinTools.Shell || command is null
            || ctx.Services.GetService<SessionSecrets.IAgentSecretEnv>() is not { } agentSecrets)
        {
            return [];
        }
        var names = (await agentSecrets.ListAsync(ctx.State.AgentId, ct)).Select(v => v.Name).ToList();
        if (names.Count == 0)
        {
            return [];
        }
        var session = SessionSecretsReferenced(ctx, descriptor, command);
        return [.. SessionSecrets.SessionSecretNames.ReferencedIn(command, names).Where(n => !session.Contains(n, StringComparer.Ordinal))];
    }

    // ---------- decide ----------

    private async Task<PhaseOutcome<ToolTaskState>> DecideAsync(TaskContext<ToolTaskState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        if (s.ApprovalRequestId is not { } requestId)
        {
            return PhaseOutcome<ToolTaskState>.Next("gate", s);
        }
        var storage = ctx.Services.GetRequiredService<IDurableStorage>();
        var answer = await InputRequestCommits.FindAnswerAsync(ctx.WakeSignals, storage, ctx.TaskId, requestId, ct);
        if (answer is null)
        {
            var version = await ctx.Services.GetRequiredService<IRuntimeStore>().GetAgentVersionAsync(s.AgentVersionId, ct);
            var minutes = version?.Config.Approval.TimeoutMinutes ?? 0;
            if (minutes <= 0)
            {
                // Woken without an answer and nothing expires: keep waiting.
                return PhaseOutcome<ToolTaskState>.Sleep("decide", s, null, [new SignalWait(InputSignals.Answer.Name, requestId.ToString())]);
            }
            // Expired. The resolution guard makes the commit fail if an answer won the race; the rerun then finds it.
            var note = $"No answer within {minutes} minutes";
            var timedOut = new InputAnswer(JsonSerializer.SerializeToElement(new ApprovalResponse { Decision = ApprovalChoice.Reject, Note = note }, OtomoJson.Options), InputAnsweredBy.Timeout, null);
            InputRequestCommits.Resolve(ctx.Tx, new InputRequestRef(requestId, s.AgentId, s.ThreadId, s.RunId), InputRequestStatus.Expired, timedOut, ctx.Time.GetUtcNow());
            return Finish(ctx, new ToolResult(ToolResultStatus.Denied, [ToolContent.FromText($"The call was rejected: {note}.")]));
        }
        if (answer.AnsweredBy == InputAnsweredBy.Cancelled)
        {
            return Finish(ctx, new ToolResult(ToolResultStatus.Denied, [ToolContent.FromText(InputRequestCommits.DismissedMessage)]));
        }
        var response = answer.Response.Deserialize<ApprovalResponse>(OtomoJson.Options);
        if (response?.Decision == ApprovalChoice.Approve)
        {
            return PhaseOutcome<ToolTaskState>.Next("execute", s);
        }
        var text = string.IsNullOrWhiteSpace(response?.Note)
            ? "The user rejected the call."
            : "The user rejected the call with this note: " + response.Note;
        return Finish(ctx, new ToolResult(ToolResultStatus.Denied, [ToolContent.FromText(text)]));
    }

    // ---------- execute ----------

    private async Task<PhaseOutcome<ToolTaskState>> ExecuteAsync(TaskContext<ToolTaskState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        using var activity = StartSpan(s, ctx.IsRerun);
        var (config, tool) = await ResolveAsync(ctx, ct);
        if (s.ExecutionStarted && tool?.Descriptor.Replay != ToolReplay.Safe)
        {
            return Finish(ctx, new ToolResult(ToolResultStatus.Interrupted, [ToolContent.FromText(InterruptedMessage)]));
        }
        if (!s.ExecutionStarted)
        {
            s.ExecutionStarted = true;
            await ctx.CommitNowAsync(tx =>
            {
                tx.Project(new ToolCallChanged(s.ToolCallId, ToolCallStatus.Running, ctx.Time.GetUtcNow()));
                ThreadEvents.EmitToolCallStatus(tx, s.ThreadId, new ToolCallStatusEventData(s.ToolCallId, s.RunId, ToolCallStatus.Running));
            }, s, ct);
        }
        if (tool is null || config is null)
        {
            return Finish(ctx, ToolResult.Error("tool_not_available", $"The tool {s.ToolName} is not available to this agent."));
        }
        var arguments = ParseArguments(s.ArgumentsJson);
        if (Validate(tool.Descriptor.InputSchema, arguments) is { } problems)
        {
            return Finish(ctx, ToolResult.Error("invalid_arguments", problems));
        }
        var invocation = Invocation(ctx, config, arguments);
        var started = ctx.Time.GetTimestamp();
        if (tool is ISleepingTool sleeping)
        {
            var sleep = await sleeping.BeginAsync(invocation, ct);
            if (sleep.Result is { } immediate)
            {
                return Finish(ctx, immediate);
            }
            s.SleepData = sleep.Data;
            s.InputRequestId = sleep.InputRequestId;
            s.ActiveMs += (long)ctx.Time.GetElapsedTime(started).TotalMilliseconds;
            return PhaseOutcome<ToolTaskState>.Sleep("resume", s, sleep.Until, [.. sleep.Waits]);
        }

        var timeout = tool.Descriptor.Timeout ?? options.Value.DefaultToolTimeout;
        using var timer = new CancellationTokenSource(timeout, ctx.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        ToolResult result;
        try
        {
            result = await tool.ExecuteAsync(invocation, linked.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = ToolResult.Error("tool_timeout", $"The tool did not finish within {timeout.TotalMinutes:0.#} minutes.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not DurableCrashException)
        {
            log.LogWarning(ex, "Tool {Tool} failed in tool call {ToolCallId}", s.ToolName, s.ToolCallId);
            result = ToolResult.Error("tool_failed", ex.Message);
        }
        s.ActiveMs += (long)ctx.Time.GetElapsedTime(started).TotalMilliseconds;
        return Finish(ctx, result);
    }

    // ---------- resume ----------

    private async Task<PhaseOutcome<ToolTaskState>> ResumeAsync(TaskContext<ToolTaskState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        using var activity = StartSpan(s, rerun: false);
        activity?.SetTag("otomo.tool.resumed", true);
        var (config, tool) = await ResolveAsync(ctx, ct);
        if (tool is not ISleepingTool sleeping || config is null)
        {
            return Finish(ctx, ToolResult.Error("tool_not_available", $"The tool {s.ToolName} is not available to this agent."));
        }
        var result = await sleeping.ResumeAsync(Invocation(ctx, config, ParseArguments(s.ArgumentsJson)), new ToolWake(s.SleepData, ctx.WakeSignals), ct);
        return Finish(ctx, result);
    }

    // ---------- abort ----------

    public override ValueTask OnAbortAsync(TaskContext<ToolTaskState> ctx, AbortReason reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        using var scope = RuntimeLogScope.Begin(log, ctx, ScopeOf);
        if (!ctx.State.Done)
        {
            CancelPendingInput(ctx);
            var result = reason == AbortReason.Cancelled
                ? new ToolResult(ToolResultStatus.Cancelled, [ToolContent.FromText("The tool call was cancelled.")])
                : ToolResult.Error("tool_failed", "The tool call failed inside otomo.");
            AppendResult(ctx, result);
        }
        return default;
    }

    // ---------- helpers ----------

    /// <summary>
    /// Cancels the approval or question the call waits on (spec 15 §6.4). The run's cancellation closes this task, so a
    /// late answer is rejected with <c>not_pending</c>; no resolution guard here, because the abort must not fail.
    /// </summary>
    private static void CancelPendingInput(TaskContext<ToolTaskState> ctx)
    {
        var s = ctx.State;
        if ((s.ApprovalRequestId ?? s.InputRequestId) is not { } requestId)
        {
            return;
        }
        var answer = new InputAnswer(JsonSerializer.SerializeToElement(new { cancelled = true }), InputAnsweredBy.Cancelled, null);
        InputRequestCommits.Resolve(ctx.Tx, new InputRequestRef(requestId, s.AgentId, s.ThreadId, s.RunId), InputRequestStatus.Cancelled, answer, ctx.Time.GetUtcNow(), guard: false);
    }

    /// <summary>The <c>otomo.tool</c> span (spec 18 §5.2), a child of the run's root span.</summary>
    private static System.Diagnostics.Activity? StartSpan(ToolTaskState s, bool rerun)
    {
        var activity = RuntimeTelemetry.StartChild("otomo.tool", s.TraceId, s.ParentSpanId);
        activity?.SetTag("gen_ai.operation.name", "execute_tool");
        activity?.SetTag("gen_ai.tool.name", s.ToolName);
        activity?.SetTag("gen_ai.tool.call.id", s.ToolCallId.ToString());
        activity?.SetTag("otomo.run.id", s.RunId.ToString());
        if (rerun)
        {
            activity?.SetTag("otomo.rerun", true);
        }
        return activity;
    }

    private static PhaseOutcome<ToolTaskState> Finish(TaskContext<ToolTaskState> ctx, ToolResult result)
    {
        // Session secret values never reach the entry, the preview, the span or the model (spec 30 §6.6).
        if (ctx.Services.GetService<SessionSecrets.ISecretRedactor>() is { } redactor)
        {
            result = SessionSecrets.SecretRedactorExtensions.Redact(redactor, ctx.State.ThreadId, result);
        }
        AppendResult(ctx, result);
        var s = ctx.State;
        return PhaseOutcome<ToolTaskState>.Complete(s, JsonSerializer.SerializeToNode(new ToolTaskResult(result.Status, s.ActiveMs), ctx.Json));
    }

    /// <summary>Appends the <c>tool.result</c> entry and projects the call's final status, in the phase's commit.</summary>
    private static void AppendResult(TaskContext<ToolTaskState> ctx, ToolResult result)
    {
        var s = ctx.State;
        var now = ctx.Time.GetUtcNow();
        var payload = new ToolResultPayload(s.ToolCallId.ToString(), result.Status, [.. result.Content], IsTruncated: false);
        var entry = ThreadEvents.AppendEntry(ctx.Tx, s.ThreadId, EntryTypes.ToolResult, payload, s.RunId, now);
        var status = StatusOf(result.Status);
        var preview = Preview(payload);
        RuntimeTelemetry.CountToolCall(s.ToolName, status);
        if (System.Diagnostics.Activity.Current is { OperationName: "otomo.tool" } span)
        {
            span.SetTag("otomo.tool.status", status.ToString());
            if (status == ToolCallStatus.Failed)
            {
                span.SetStatus(System.Diagnostics.ActivityStatusCode.Error, result.Content.Count > 0 ? result.Content[0].Text : null);
            }
        }
        ctx.Tx.Project(seqs => new ToolCallChanged(s.ToolCallId, status, now, preview, seqs.Of(entry)));
        ThreadEvents.EmitToolCallStatus(ctx.Tx, s.ThreadId, new ToolCallStatusEventData(s.ToolCallId, s.RunId, status));
        s.Done = true;
    }

    public static ToolCallStatus StatusOf(ToolResultStatus status) => status switch
    {
        ToolResultStatus.Ok => ToolCallStatus.Succeeded,
        ToolResultStatus.Denied => ToolCallStatus.Denied,
        ToolResultStatus.Interrupted => ToolCallStatus.Interrupted,
        ToolResultStatus.Cancelled => ToolCallStatus.Cancelled,
        _ => ToolCallStatus.Failed,
    };

    private static string Preview(ToolResultPayload payload)
    {
        var text = Context.ContextBuilder.RenderToolResult(payload, PreviewChars);
        return text.Length <= PreviewChars ? text : text[..PreviewChars];
    }

    private static async Task<(AgentConfig? Config, IAgentTool? Tool)> ResolveAsync(TaskContext<ToolTaskState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var version = await ctx.Services.GetRequiredService<IRuntimeStore>().GetAgentVersionAsync(s.AgentVersionId, ct);
        if (version is null)
        {
            return (null, null);
        }
        var config = RunTaskDefinition.EffectiveConfig(version.Config, s.OutputTypeId);
        var tools = await ctx.Services.GetRequiredService<IToolRegistry>().ResolveAsync(s.AgentId, config, ct);
        return (config, tools.Find(s.ToolName));
    }

    private static ToolInvocation Invocation(TaskContext<ToolTaskState> ctx, AgentConfig config, JsonElement arguments)
    {
        var s = ctx.State;
        return new ToolInvocation(s.ToolCallId, s.RunId, s.ThreadId, s.AgentId, config, arguments, new ToolHost(ctx));
    }

    private static JsonElement ParseArguments(string json)
    {
        try
        {
            return JsonElement.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        }
        catch (JsonException)
        {
            return JsonElement.Parse("null");
        }
    }

    /// <summary>Null when the arguments match the schema, otherwise a description of the problems for the model.</summary>
    public static string? Validate(JsonElement schema, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return "The arguments must be a JSON object.";
        }
        var result = JsonSchema.FromText(schema.GetRawText()).Evaluate(arguments, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid)
        {
            return null;
        }
        var problems = (result.Details ?? [])
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{(d.InstanceLocation.ToString() is { Length: > 0 } at ? at : "/")}: {e.Value}"))
            .Distinct()
            .Take(20)
            .ToList();
        return "The arguments do not match the tool's schema:\n" + (problems.Count > 0 ? string.Join('\n', problems) : "- invalid");
    }

    private sealed class ToolHost(TaskContext<ToolTaskState> ctx) : IToolHost
    {
        public IServiceProvider Services => ctx.Services;

        public Guid TaskId => ctx.TaskId;

        public TimeProvider Time => ctx.Time;

        public CommitBuilder Tx => ctx.Tx;

        public Task<T> MemoAsync<T>(string key, Func<CancellationToken, Task<T>> compute, CancellationToken ct) =>
            ctx.MemoAsync("tool:" + key, compute, ct);

        public async Task<ISandboxSession> GetSandboxAsync(CancellationToken ct)
        {
            var manager = ctx.Services.GetService<ISandboxManager>()
                ?? throw new OtomoException("sandbox_unavailable", "This server has no sandbox provider.", 503);
            var session = await manager.GetSessionAsync(ctx.State.AgentId, ct);
            await SandboxUploads.SyncAsync(session, ctx.Services, ctx.State.ThreadId, ct);
            // Skills are synced before the run's tools use the sandbox (spec 12 §6); unchanged skills cost one manifest read.
            var store = ctx.Services.GetRequiredService<IRuntimeStore>();
            var version = await store.GetAgentVersionAsync(ctx.State.AgentVersionId, ct);
            var config = version is null ? null : RunTaskDefinition.EffectiveConfig(version.Config, ctx.State.OutputTypeId);
            await SkillSync.SyncAsync(session, ctx.Services, config is null ? [] : await Outputs.EffectiveSkills.IdsAsync(store, config, ct), ct);
            // The output type's template too (spec 14 §5.3); an unchanged template costs one manifest read.
            await Outputs.TemplateSync.SyncAsync(session, ctx.Services, config, ct);
            return session;
        }

        public void ReportProgress(string message)
        {
            if (ctx.Services.GetService<IEventPublisher>() is not { } publisher)
            {
                return;
            }
            var s = ctx.State;
            if (ctx.Services.GetService<SessionSecrets.ISecretRedactor>() is { } redactor)
            {
                message = redactor.Redact(s.ThreadId, message);
            }
            var data = new ToolCallProgressEventData(s.ToolCallId, s.RunId, message);
            _ = PublishAsync(publisher, RuntimeTopics.Thread(s.ThreadId), data);
        }

        private static async Task PublishAsync(IEventPublisher publisher, string topic, ToolCallProgressEventData data)
        {
            try
            {
                await publisher.PublishAsync(topic, RuntimeEvents.ToolCallProgress, data, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Progress is a hint for the UI; losing one is fine.
            }
        }
    }
}
