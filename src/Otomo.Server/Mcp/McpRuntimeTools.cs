using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entries;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Tasks;
using Otomo.Runtime.Threads;
using Otomo.Runtime.Tools;
using Otomo.Runtime.Tools.Browser;
using Otomo.Runtime.Tools.Builtin;
using Otomo.Server.Orchestration;

namespace Otomo.Server.Mcp;

/// <summary>
/// The rest of a native agent's tools on otomo's MCP server, so external CLI agents get the same tools as agents of the
/// otomo harness: whatever the tool registry resolves for the agent's config (knowledge, the agent's MCP servers,
/// delegation, and tools of later specs), with the native descriptor, approval key, summary and preview. Left out are the
/// tools the CLI has itself (the configurable built-ins: shell, files, <c>web_fetch</c>, <c>update_plan</c>, <c>wait</c>;
/// skills, which the CLI loads from its skills folder), those this server offers in its own way (<c>ask_user</c>,
/// <c>publish_artifact</c>, the browser and workspace-control tools), and sleeping tools other than
/// <c>delegate_to_agent</c>, which an MCP call cannot run. Calls need one of the agent's active runs. The agent's MCP
/// servers are called by otomo, so their credentials never enter the sandbox.
/// </summary>
internal static class McpRuntimeTools
{
    /// <summary>A waiting <c>delegate_to_agent</c> looks at the child run after every commit, and at least this often.</summary>
    public static readonly TimeSpan DelegationRecheck = TimeSpan.FromSeconds(30);

    private static readonly HashSet<string> OwnTools = new(BuiltinToolNames.Configurable, StringComparer.Ordinal) { LoadSkillTool.Name };

    /// <summary>The tools for this agent's config, wrapped for the MCP server.</summary>
    public static async Task<IReadOnlyList<OtomoMcpTool>> ForAgentAsync(IServiceProvider services, Guid agentId, AgentConfig config, CancellationToken ct)
    {
        var set = await services.GetRequiredService<IToolRegistry>().ResolveAsync(agentId, config, ct);
        return [.. set.Tools.Where(Offered).Select(ToMcp)];
    }

    private static bool Offered(IAgentTool tool) =>
        !OwnTools.Contains(tool.Descriptor.Name)
        && tool is not BrowserTool and not WorkspaceAgentTool
        && (tool is not ISleepingTool || tool is DelegateToAgentTool);

    private static OtomoMcpTool ToMcp(IAgentTool tool)
    {
        var d = tool.Descriptor;
        return new OtomoMcpTool(d.Name, d.Description, d.InputSchema, d.Risk, ForAgents: true, (call, ct) => RunAsync(tool, call, ct))
        {
            Descriptor = d,
            RequiresRun = true,
            Summarize = tool is IApprovalSummary summary ? async (call, ct) => await summary.SummarizeAsync(await InvocationAsync(call, ct), ct) : null,
            Preview = tool is IApprovalPreview preview ? async (call, ct) => await preview.PreviewAsync(await InvocationAsync(call, ct), ct) : null,
        };
    }

    private static async Task<object> RunAsync(IAgentTool tool, OtomoMcpCall call, CancellationToken ct)
    {
        if (ToolTaskDefinition.Validate(tool.Descriptor.InputSchema, call.Arguments) is { } problems)
        {
            throw OtomoException.Validation("invalid_arguments", problems);
        }
        var invocation = await InvocationAsync(call, ct);
        var result = tool is DelegateToAgentTool ? await DelegateAsync(invocation, ct) : await ExecuteAsync(tool, invocation, ct);
        // The CLI's model never sees a session secret value either (spec 30 §6.6).
        if (call.Services.GetService<Otomo.Runtime.SessionSecrets.ISecretRedactor>() is { } redactor)
        {
            result = Otomo.Runtime.SessionSecrets.SecretRedactorExtensions.Redact(redactor, invocation.ThreadId, result);
        }
        return await McpBrowserTools.ToCallResultAsync(call.Services, result, ct);
    }

    /// <summary>
    /// Runs the tool with the timeout its tool task would give it: the CLIs wait 24 hours for otomo's calls (D85), so a
    /// tool that hangs must end here.
    /// </summary>
    internal static async Task<ToolResult> ExecuteAsync(IAgentTool tool, ToolInvocation invocation, CancellationToken ct)
    {
        var timeout = tool.Descriptor.Timeout ?? invocation.Host.Services.GetRequiredService<IOptions<RuntimeOptions>>().Value.DefaultToolTimeout;
        using var timer = new CancellationTokenSource(timeout, invocation.Host.Time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        try
        {
            return await tool.ExecuteAsync(invocation, linked.Token);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return ToolResult.Error("tool_timeout", $"The tool did not finish within {timeout.TotalMinutes:0.#} minutes.");
        }
    }

    /// <summary>The call as an invocation in the agent's run, with the agent's current config.</summary>
    private static async Task<ToolInvocation> InvocationAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var runId = caller.RunId ?? throw OtomoException.Validation("run_required", $"This tool works only during one of your runs: send the run ID in {OtomoMcpServer.RunHeader}.");
        var services = call.Services;
        var store = services.GetRequiredService<IRuntimeStore>();
        var agent = await store.GetAgentAsync(caller.Identity.AgentId, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var config = (await store.GetAgentVersionAsync(agent.CurrentVersionId, ct))?.Config ?? new AgentConfig();
        var threadId = await services.GetRequiredService<OtomoDbContext>().Runs.AsNoTracking()
            .Where(r => r.Id == runId).Select(r => (Guid?)r.ThreadId).FirstOrDefaultAsync(ct)
            ?? throw OtomoException.NotFound("run_not_found", "The run does not exist.");
        return new ToolInvocation(call.CallId, runId, threadId, agent.Id, config, call.Arguments, new McpToolHost(services, agent.Id));
    }

    // ---- delegate_to_agent ------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>delegate_to_agent</c> without a durable tool task (spec 17 §6.2): the same checks, attachments, child thread,
    /// submission and thread entry; <c>wait</c> holds the MCP call until the child run ends and returns what the native
    /// tool returns. The child is not a child task (there is no tool task), so when the call is dropped (the CLI's run was
    /// cancelled) a waiting call cancels the child itself, as D26 does for native runs.
    /// </summary>
    private static async Task<ToolResult> DelegateAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        var task = DelegationToolProvider.StringArg(args, "task")?.Trim() ?? "";
        var mode = DelegationToolProvider.StringArg(args, "mode") == "async" ? DelegationMode.Async : DelegationMode.Wait;
        var attachments = args.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct().ToList()
            : [];
        if (task.Length == 0)
        {
            return ToolResult.Error("invalid_arguments", "Give the task.");
        }
        var plan = await DelegateToAgentTool.PlanAsync(invocation, mode, attachments.Count > 0, ct);
        if (plan.ErrorCode is { } code)
        {
            return ToolResult.Error(code, plan.ErrorMessage ?? "The delegation is not allowed.");
        }
        var copied = attachments.Count == 0 ? new DelegateToAgentTool.CopyOutcome([], null, null) : await DelegateToAgentTool.CopyAsync(invocation, plan, attachments, ct);
        if (copied.ErrorCode is { } copyError)
        {
            return ToolResult.Error(copyError, copied.ErrorMessage ?? "The attachments could not be copied.");
        }
        await DelegateToAgentTool.EnsureThreadAsync(invocation, plan, ct);
        var services = invocation.Host.Services;
        var time = invocation.Host.Time;
        // From the submission on: a call dropped before it waits must not leave a child run that nobody waits for.
        try
        {
            if (await DelegateToAgentTool.SubmitAsync(invocation, plan, task, copied.Paths, parentTaskId: null, ct) is { } rejected)
            {
                return ToolResult.Error("delegation_rejected", rejected);
            }
            await services.GetRequiredService<DurableHarness>().CommitAsync(tx => ThreadEvents.AppendEntry(tx, invocation.ThreadId, EntryTypes.Delegation,
                new DelegationPayload(plan.AgentId, plan.ThreadId, plan.RunId, mode, DelegationToolProvider.Cut(task, DelegateToAgentTool.CardTaskChars)),
                invocation.RunId, time.GetUtcNow()), ct);

            if (mode == DelegationMode.Async)
            {
                return ToolResult.Json(new
                {
                    status = "started",
                    agent = plan.Slug,
                    runId = plan.RunId,
                    threadId = plan.ThreadId,
                    note = "The other agent works on it now. Call get_delegation_result with this runId for its answer.",
                });
            }
            var pulse = services.GetRequiredService<CommitPulse>();
            while (true)
            {
                var next = pulse.Next;
                var result = await DelegationResults.ReadAsync(services, plan.RunId, plan.Slug, ct);
                switch (result.Status)
                {
                    case DelegationResultStatus.Completed:
                        return ToolResult.Json(result.ToJson());
                    case DelegationResultStatus.Cancelled:
                        return ToolResult.Error("delegation_cancelled", $"The run of {plan.Slug} was cancelled before it finished.");
                    case DelegationResultStatus.Failed:
                        return ToolResult.Error("delegation_failed", $"The run of {plan.Slug} failed: {result.Error ?? "unknown error"}");
                }
                try
                {
                    await next.WaitAsync(DelegationRecheck, time, ct);
                }
                catch (TimeoutException)
                {
                    // Look again.
                }
            }
        }
        catch (OperationCanceledException) when (mode == DelegationMode.Wait && ct.IsCancellationRequested)
        {
            await CancelChildAsync(services, time, plan);
            throw;
        }
    }

    /// <summary>Cancels the child run of a dropped waiting call: its task, or its place in the thread's queue.</summary>
    private static async Task CancelChildAsync(IServiceProvider services, TimeProvider time, DelegationPlan plan)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        try
        {
            var harness = services.GetRequiredService<DurableHarness>();
            if (await harness.GetTaskAsync(plan.RunId, ct) is null
                && await QueuedRuns.CancelAsync(harness, services.GetRequiredService<IDurableStorage>(), time, plan.ThreadId, plan.RunId, plan.AgentId, ct))
            {
                return;
            }
            await harness.CancelTaskAsync(plan.RunId, $"{plan.ParentName} (@{plan.ParentSlug}) stopped waiting for the delegation.", ct);
        }
        catch (Exception ex) when (ex is OtomoException or OperationCanceledException or DurableCommitException)
        {
            // Best effort: the child then runs to its end on its own, like an async delegation.
        }
    }
}
