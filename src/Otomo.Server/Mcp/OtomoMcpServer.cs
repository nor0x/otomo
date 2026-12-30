using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Inputs;
using Otomo.Durable;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Artifacts;
using Otomo.Runtime.Inputs;
using Otomo.Runtime.SessionSecrets;
using Otomo.Runtime.Tools;
using Otomo.Sandbox;
using Otomo.Sandbox.Bridge;
using Otomo.Server.Runtime;

namespace Otomo.Server.Mcp;

/// <summary>Who calls otomo's MCP server (spec 13 §6.5): an agent through its sandbox's host bridge, or a signed-in user.</summary>
public abstract record OtomoMcpCaller
{
    private OtomoMcpCaller()
    {
    }

    /// <summary><c>RunId</c>: the run named by <c>X-Otomo-Run</c>, when the call belongs to one of the agent's active runs.</summary>
    public sealed record Agent(BridgeIdentity Identity, Guid? RunId) : OtomoMcpCaller;

    public sealed record User(Guid UserId) : OtomoMcpCaller;
}

/// <summary>A tool of otomo's MCP server. <c>ForAgents</c>: offered to agent identities; otherwise to users only.</summary>
internal sealed record OtomoMcpTool(
    string Name,
    string Description,
    JsonElement Schema,
    ToolRisk Risk,
    bool ForAgents,
    Func<OtomoMcpCall, CancellationToken, Task<object>> Run)
{
    /// <summary>False when the tool applies the approval policy itself (<c>permission_prompt</c>: it asks about another tool).</summary>
    public bool Gated { get; init; } = true;

    /// <summary>The descriptor the approval gate sees (risk, approval key, default approval); null: one made from this record.</summary>
    public ToolDescriptor? Descriptor { get; init; }

    /// <summary>For agent tools that depend on the agent's config (the browser tools, D79); null: always offered.</summary>
    public Func<AgentConfig, IServiceProvider, bool>? OfferedTo { get; init; }

    /// <summary>The call works only as part of one of the agent's active runs (the workspace-control tools).</summary>
    public bool RequiresRun { get; init; }

    /// <summary>The one-line summary on the approval card (<see cref="IApprovalSummary"/>).</summary>
    public Func<OtomoMcpCall, CancellationToken, Task<string?>>? Summarize { get; init; }

    /// <summary>Refuses an agent's call before the gate (<see cref="IApprovalRefusal"/>, spec 32 §8); null lets it go on.</summary>
    public Func<OtomoMcpCall, CancellationToken, Task<OtomoMcpServer.GateRefusal?>>? Refuse { get; init; }

    /// <summary>The before and after on the approval card (<see cref="IApprovalPreview"/>, D34).</summary>
    public Func<OtomoMcpCall, CancellationToken, Task<ApprovalPreview?>>? Preview { get; init; }

    /// <summary>
    /// The reason a call needs no approval (<see cref="IApprovalExemption"/>, D71); only for tools whose descriptor has
    /// source <c>Workspace</c>.
    /// </summary>
    public Func<OtomoMcpCall, CancellationToken, Task<string?>>? Exempt { get; init; }
}

internal sealed record OtomoMcpCall(IServiceProvider Services, OtomoMcpCaller Caller, JsonElement Arguments)
{
    public string? String(string name) =>
        Arguments.ValueKind == JsonValueKind.Object && Arguments.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public Guid RequiredGuid(string name) =>
        Guid.TryParse(String(name), out var id) ? id : throw OtomoException.Validation("invalid_arguments", $"'{name}' must be an ID.");

    /// <summary>The call's ID, the tool call ID of the native tools it runs (e.g. for an MCP server's questions).</summary>
    public Guid CallId { get; init; } = Guid.CreateVersion7();

    /// <summary>The preview the user approved this call with; null when the call ran without asking.</summary>
    public ApprovalPreview? ApprovedPreview { get; init; }

    public BridgeIdentity AgentIdentity => ((OtomoMcpCaller.Agent)Caller).Identity;

    public Guid UserId => ((OtomoMcpCaller.User)Caller).UserId;
}

/// <summary>
/// otomo's own MCP server (spec 13 §6.5, MC-07). The caller's identity selects the tools: agents get their own otomo
/// tools and every call goes through the approval gate with the agent's policy, exactly like native calls (an "ask" without
/// a run to ask in is refused); users get the workspace tools and are trusted. User tools are never offered to agents.
/// Agents whose browser is on also get the browser tools of spec 10 (D79, <see cref="McpBrowserTools"/>), and agents with
/// workspace control its tools, home tools included (spec 17 §5.3, <see cref="McpWorkspaceTools"/>). The rest of the
/// tools a native agent with the same config has (knowledge, its MCP servers, delegation) come from the tool registry
/// (<see cref="McpRuntimeTools"/>), so external CLI agents have the same tools as native ones, minus those the CLI has itself.
/// Users get the workspace-control tools of spec 17.
/// </summary>
public static class OtomoMcpServer
{
    public const string RunHeader = "X-Otomo-Run";

    /// <summary>How long an agent's call waits for an approval or an answer.</summary>
    public static readonly TimeSpan InputTimeout = TimeSpan.FromMinutes(30);

    private static JsonElement Schema(string json) => JsonElement.Parse(json);

    /// <summary><c>publish_artifact</c> for external agents (spec 14 §5.1): the native tool's arguments; files come from the agent's sandbox.</summary>
    internal static readonly OtomoMcpTool PublishArtifactTool = new(
        "publish_artifact",
        "Publishes files or folders from your sandbox workspace (paths), or text (content), as an otomo artifact; with artifactId, a new version.",
        Schema(ArtifactPublisher.Schema), ToolRisk.ReadOnly, ForAgents: true, PublishArtifactAsync);

    private static readonly OtomoMcpTool[] Tools =
    [
        // Agent identity
        new("get_agent_status", "Returns your own status: name, state, active runs and pending questions.",
            Schema("""{ "type": "object", "properties": {} }"""), ToolRisk.ReadOnly, ForAgents: true, GetAgentStatusAsync),
        new("ask_user", "Asks the user a question and waits for the answer (only during one of your runs).",
            Schema("""
            {
              "type": "object",
              "properties": {
                "question": { "type": "string", "description": "The question (markdown)." },
                "options": { "type": "array", "items": { "type": "string" }, "description": "Optional answers to pick from." }
              },
              "required": ["question"]
            }
            """), ToolRisk.ReadOnly, ForAgents: true, AskUserAsync),
        new("request_secret",
            "Asks the user for a secret you need, such as an API token or a password, and waits until it's provided (only during one of your runs). " +
            "You never see the value: it is written to a file you can read in your commands, and from your next turn on it is also an " +
            "environment variable. Never ask for secrets in chat.",
            Otomo.Runtime.Tools.Builtin.RequestSecretTool.Schema, ToolRisk.ReadOnly, ForAgents: true, RequestSecretAsync),
        PublishArtifactTool,
        PermissionPromptTool.Tool,

        // User identity
        new("list_agents", "Lists the agents of the workspace with their status.",
            Schema("""{ "type": "object", "properties": {} }"""), ToolRisk.ReadOnly, ForAgents: false, ListAgentsAsync),
        new("get_agent", "Returns an agent's settings summary and status.",
            Schema("""{ "type": "object", "properties": { "agentId": { "type": "string" } }, "required": ["agentId"] }"""), ToolRisk.ReadOnly, ForAgents: false, GetAgentAsync),
        new("send_message", "Sends a message to an agent (in a new thread, or in threadId) and starts a run; returns the thread and run IDs.",
            Schema("""
            {
              "type": "object",
              "properties": {
                "agentId": { "type": "string" },
                "text": { "type": "string" },
                "threadId": { "type": "string", "description": "Optional: continue this thread." }
              },
              "required": ["agentId", "text"]
            }
            """), ToolRisk.Write, ForAgents: false, SendMessageAsync),
        new("get_thread_entries", "Returns the entries of a thread after a sequence number.",
            Schema("""
            {
              "type": "object",
              "properties": { "threadId": { "type": "string" }, "afterSeq": { "type": "integer" }, "limit": { "type": "integer" } },
              "required": ["threadId"]
            }
            """), ToolRisk.ReadOnly, ForAgents: false, GetThreadEntriesAsync),
        new("list_input_requests", "Lists the questions and approvals that wait for the user.",
            Schema("""{ "type": "object", "properties": {} }"""), ToolRisk.ReadOnly, ForAgents: false, ListInputRequestsAsync),
        new("answer_input_request", "Answers a question or approval (response as in the API: selectedOptionIds/text/formValues or decision).",
            Schema("""
            {
              "type": "object",
              "properties": { "requestId": { "type": "string" }, "response": { "type": "object" } },
              "required": ["requestId", "response"]
            }
            """), ToolRisk.Write, ForAgents: false, AnswerInputRequestAsync),
        new("list_artifacts", "Lists the artifacts of the workspace.",
            Schema("""{ "type": "object", "properties": {} }"""), ToolRisk.ReadOnly, ForAgents: false, ListArtifactsAsync),
        new("get_artifact", "Returns an artifact's details.",
            Schema("""{ "type": "object", "properties": { "artifactId": { "type": "string" } }, "required": ["artifactId"] }"""), ToolRisk.ReadOnly, ForAgents: false, GetArtifactAsync),

        // Workspace-control tools for users (spec 17 §5.3): trusted, so no approval. list_agents and send_message are the ones above.
        .. Orchestration.WorkspaceControl.ForUsers(["list_agents", "send_message"]).Select(t => new OtomoMcpTool(t.Name, t.Description, t.Schema, t.Risk, ForAgents: false,
            (call, ct) => t.Run(new Orchestration.WorkspaceCall(call.Services, Orchestration.WorkspaceCaller.ForUser(call.UserId), call.Arguments), ct))),
    ];

    /// <summary>Agent tools offered only when the agent's config allows them.</summary>
    private static readonly OtomoMcpTool[] ConditionalTools = [.. McpBrowserTools.Tools, .. McpWorkspaceTools.Tools];

    /// <summary>The tool names always offered to a caller (for tests and the UI); agents may get <see cref="ConditionalTools"/> too.</summary>
    public static IReadOnlyList<string> ToolNames(bool agent) => [.. Tools.Where(t => t.ForAgents == agent).Select(t => t.Name)];

    /// <summary>The tools a caller gets: the fixed set, plus for an agent the conditional tools its current config allows.</summary>
    private static async Task<Dictionary<string, OtomoMcpTool>> OfferedAsync(IServiceProvider services, OtomoMcpCaller caller, CancellationToken ct)
    {
        var agent = caller as OtomoMcpCaller.Agent;
        var offered = Tools.Where(t => t.ForAgents == (agent is not null)).ToDictionary(t => t.Name, StringComparer.Ordinal);
        if (agent is not null)
        {
            var store = services.GetRequiredService<IRuntimeStore>();
            var config = await store.GetAgentAsync(agent.Identity.AgentId, ct) is { } entity
                ? (await store.GetAgentVersionAsync(entity.CurrentVersionId, ct))?.Config
                : null;
            foreach (var tool in ConditionalTools.Where(t => config is not null && t.OfferedTo!(config, services)))
            {
                offered[tool.Name] = tool;
            }
            if (config is not null)
            {
                // With delegation on, get_agent_status is the native one: the agents it may delegate to.
                foreach (var tool in await McpRuntimeTools.ForAgentAsync(services, agent.Identity.AgentId, config, ct))
                {
                    offered[tool.Name] = tool;
                }
            }
        }
        return offered;
    }

    /// <summary>Sets the list and call handlers for <paramref name="caller"/>; the SDK tool collection stays empty.</summary>
    public static void Configure(McpServerOptions options, OtomoMcpCaller caller)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(caller);
        options.ServerInfo = new Implementation { Name = "otomo", Version = typeof(OtomoMcpServer).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" };
        options.Capabilities ??= new ServerCapabilities();
        options.Capabilities.Tools = new ToolsCapability();
        options.Handlers.ListToolsHandler = async (request, ct) =>
        {
            var services = request.Services ?? throw new InvalidOperationException("The MCP server has no services.");
            var offered = await OfferedAsync(services, caller, ct);
            return new ListToolsResult
            {
                Tools = [.. offered.Values.Select(t => new Tool
                {
                    Name = t.Name,
                    Description = t.Description,
                    InputSchema = t.Schema,
                    Annotations = new ToolAnnotations { ReadOnlyHint = t.Risk == ToolRisk.ReadOnly, DestructiveHint = t.Risk == ToolRisk.Destructive ? true : null },
                })],
            };
        };
        options.Handlers.CallToolHandler = async (request, ct) =>
        {
            var name = request.Params?.Name ?? "";
            var services = request.Services ?? throw new InvalidOperationException("The MCP server has no services.");
            if (!(await OfferedAsync(services, caller, ct)).TryGetValue(name, out var tool))
            {
                return Error("tool_not_available", $"There is no tool '{name}' for you.");
            }
            var arguments = JsonSerializer.SerializeToElement(request.Params?.Arguments ?? new Dictionary<string, JsonElement>(), McpJsonUtilities.DefaultOptions);
            try
            {
                if (tool.RequiresRun && caller is OtomoMcpCaller.Agent { RunId: null })
                {
                    return Error("run_required", $"This tool works only during one of your runs: send the run ID in {RunHeader}.");
                }
                var call = new OtomoMcpCall(services, caller, arguments);
                if (caller is OtomoMcpCaller.Agent && tool.Refuse is { } refuse && await refuse(call, ct) is { } refusal)
                {
                    return Error(refusal.Code, refusal.Message);
                }
                if (caller is OtomoMcpCaller.Agent a && tool.Gated)
                {
                    var gate = await GateAsync(services, a, tool, arguments, ct);
                    if (gate.Refused is { } refused)
                    {
                        return Error(refused.Code, refused.Message);
                    }
                    call = call with { ApprovedPreview = gate.ApprovedPreview };
                }
                var value = await tool.Run(call, ct);
                if (value is CallToolResult direct)
                {
                    return direct;
                }
                var json = JsonSerializer.SerializeToElement(value, OtomoJson.Options);
                return new CallToolResult { Content = [new TextContentBlock { Text = json.GetRawText() }], StructuredContent = json };
            }
            catch (OtomoException ex)
            {
                return Error(ex.ErrorCode, ex.Message);
            }
        };
    }

    private static CallToolResult Error(string code, string message) =>
        new() { Content = [new TextContentBlock { Text = $"Error ({code}): {message}" }], IsError = true };

    /// <summary>
    /// The approval gate for agent identities (spec 15 §6.1, D16): block lists and the policy apply as for native calls.
    /// "Ask" becomes an approval request in the bound run's thread, or a refusal when the call belongs to no run.
    /// </summary>
    internal static async Task<GateRefusal?> GateAgentCallAsync(IServiceProvider services, OtomoMcpCaller.Agent caller, OtomoMcpTool tool, JsonElement arguments, CancellationToken ct) =>
        (await GateAsync(services, caller, tool, arguments, ct)).Refused;

    /// <summary>The gate's verdict: refused, or allowed (with the preview the user approved, when the call asked).</summary>
    private static async Task<GateOutcome> GateAsync(IServiceProvider services, OtomoMcpCaller.Agent caller, OtomoMcpTool tool, JsonElement arguments, CancellationToken ct)
    {
        var store = services.GetRequiredService<IRuntimeStore>();
        var agent = await store.GetAgentAsync(caller.Identity.AgentId, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var config = (await store.GetAgentVersionAsync(agent.CurrentVersionId, ct))?.Config ?? new AgentConfig();
        var run = caller.RunId is { } runId ? await services.GetRequiredService<OtomoDbContext>().Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) : null;
        var descriptor = tool.Descriptor ?? new ToolDescriptor(tool.Name, tool.Description, tool.Schema, ToolSource.Builtin, tool.Risk, ToolReplay.Interrupted, ToolNeeds.None);
        var call = new OtomoMcpCall(services, caller, arguments);
        var context = new ApprovalContext(agent.Id, run?.ThreadId ?? Guid.Empty, run?.Id ?? Guid.Empty, config, descriptor, arguments, new CallerIdentity.Agent(agent.Id))
        {
            // Only a workspace-control tool can waive its approval, and only for itself (D71).
            Exemption = tool.Exempt is { } exempt && descriptor.Source == ToolSource.Workspace ? await exempt(call, ct) : null,
        };
        if (run is not null)
        {
            var doc = await services.GetRequiredService<IDurableStorage>().GetStateDocAsync(run.ThreadId, ThreadDocs.Approvals, ct);
            context = context with { ThreadAllow = EntryJson.Read<ThreadApprovalsDoc>(doc?.Value)?.Allow ?? [] };
        }
        var decision = await services.GetRequiredService<IApprovalGate>().EvaluateAsync(context, ct);
        switch (decision)
        {
            case GateDecision.Allow:
                return new GateOutcome(null, null);
            case GateDecision.Deny deny:
                return new GateOutcome(new GateRefusal("denied", $"Denied by your approval policy: {deny.Reason}"), null);
        }
        if (run is null)
        {
            return new GateOutcome(new GateRefusal("approval_required", $"This call needs the user's approval ({decision.Reason}), but it is not part of one of your runs."), null);
        }
        var preview = tool.Preview is { } previewer ? await previewer(call, ct) : null;
        var payload = new ApprovalPayload
        {
            ToolName = descriptor.Name,
            ToolSource = descriptor.Source,
            Arguments = arguments,
            ApprovalKey = descriptor.KeyOf(arguments),
            Risk = descriptor.Risk.ToString(),
            Reason = decision.Reason,
            Summary = tool.Summarize is { } summarize ? await summarize(call, ct) : null,
            Preview = preview,
            // Tools that always ask cannot be remembered (spec 15 §6.1 rule 2); the rest only with this call's key (§6.4).
            RememberPatterns = descriptor.AlwaysAsk || descriptor.Source == ToolSource.Workspace
                ? []
                : [.. ApprovalMatcher.ExactPatterns(descriptor.Name, descriptor.KeyOf(arguments), descriptor.KeyKind)],
        };
        var answer = await services.GetRequiredService<InProcessInputs>().AskAsync(
            new InputRequestDraft(agent.Id, agent.Name, run.ThreadId, run.Id, null, InputRequestKind.Approval, payload, null, null), InputTimeout, ct);
        var approved = answer is { AnsweredBy: InputAnsweredBy.User }
            && answer.Response.Deserialize<ApprovalResponse>(OtomoJson.Options)?.Decision == ApprovalChoice.Approve;
        return approved
            ? new GateOutcome(null, preview)
            : new GateOutcome(new GateRefusal("rejected", answer is null ? "The approval request expired." : "The user did not approve the call."), null);
    }

    internal sealed record GateRefusal(string Code, string Message);

    private sealed record GateOutcome(GateRefusal? Refused, ApprovalPreview? ApprovedPreview);

    /// <summary>The run an agent's call belongs to: one of its own runs that is still active, or none.</summary>
    public static async Task<Guid?> ResolveRunAsync(OtomoDbContext db, BridgeIdentity identity, string? header, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(identity);
        if (!Guid.TryParse(header, out var runId))
        {
            return null;
        }
        var active = await db.Runs.AsNoTracking().AnyAsync(r => r.Id == runId && r.AgentId == identity.AgentId
            && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput), ct);
        return active ? runId : null;
    }

    // ---- agent tools ------------------------------------------------------------------------------------------------

    private static async Task<object> GetAgentStatusAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var id = call.AgentIdentity.AgentId;
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var state = await db.AgentRuntimeStates.AsNoTracking().FirstOrDefaultAsync(s => s.AgentId == id, ct);
        return new
        {
            agentId = id,
            name = agent.Name,
            status = (state?.Status ?? AgentStatus.Idle).ToString(),
            activeRuns = state?.ActiveRunCount ?? 0,
            pendingInputs = state?.PendingInputCount ?? 0,
            currentActivity = state?.CurrentActivity,
        };
    }

    private static async Task<object> AskUserAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var question = call.String("question");
        if (string.IsNullOrWhiteSpace(question))
        {
            throw OtomoException.Validation("invalid_arguments", "'question' is required.");
        }
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var run = caller.RunId is { } runId ? await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) : null;
        if (run is null)
        {
            throw OtomoException.Validation("run_required", $"Questions need one of your active runs: send the run ID in {RunHeader}.");
        }
        var options = call.Arguments.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Array
            ? o.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select((x, i) => new QuestionOption($"o{i + 1}", x.GetString()!)).ToArray()
            : null;
        var agent = await db.Agents.AsNoTracking().FirstAsync(a => a.Id == caller.Identity.AgentId, ct);
        var payload = new QuestionPayload
        {
            Prompt = question,
            Options = options is { Length: > 0 } ? options : null,
            Source = QuestionSources.Bridge,
            TimeoutMinutes = (int)InputTimeout.TotalMinutes,
        };
        var answer = await call.Services.GetRequiredService<InProcessInputs>().AskAsync(
            new InputRequestDraft(agent.Id, agent.Name, run.ThreadId, run.Id, null, InputRequestKind.Question, payload, null, null), InputTimeout, ct);
        if (answer is null)
        {
            return new { answered = false, reason = "The question expired." };
        }
        if (answer.AnsweredBy != InputAnsweredBy.User)
        {
            return new { answered = false, reason = InputRequestCommits.DismissedMessage };
        }
        var response = answer.Response.Deserialize<QuestionResponse>(OtomoJson.Options);
        var selected = response?.SelectedOptionIds?.Select(id => options?.FirstOrDefault(x => x.Id == id)?.Label ?? id).ToArray();
        return new { answered = true, text = response?.Text, selected };
    }

    /// <summary>
    /// <c>request_secret</c> for external CLI agents (spec 30 §6.4): a <c>Secret</c> request in the run's thread, held like
    /// <c>ask_user</c>. A provided secret is written to the sandbox's tmpfs, where the CLI reads it now and through
    /// <c>EnvFiles</c> from its next launch on. The value is never in the result.
    /// </summary>
    private static async Task<object> RequestSecretAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var run = caller.RunId is { } runId ? await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) : null;
        if (run is null)
        {
            throw OtomoException.Validation("run_required", $"Secrets need one of your active runs: send the run ID in {RunHeader}.");
        }
        var agent = await db.Agents.AsNoTracking().FirstAsync(a => a.Id == caller.Identity.AgentId, ct);
        var version = await db.AgentVersions.AsNoTracking().FirstAsync(v => v.Id == agent.CurrentVersionId, ct);
        var plan = await Otomo.Runtime.Tools.Builtin.RequestSecretTool.PlanAsync(
            call.Services, run.ThreadId, agent.Id, version.Config, call.Arguments, SecretSources.Bridge, ct);
        if (plan.ErrorCode is { } code)
        {
            throw OtomoException.Validation(code, plan.Error!);
        }
        if (plan.AgentSecret is { } agentSecret)
        {
            return Otomo.Runtime.Tools.Builtin.SecretRequestPlan.AgentSecretResult(agentSecret);
        }
        var secrets = call.Services.GetRequiredService<ISessionSecretStore>();
        var name = plan.Available?.Name ?? plan.Payload!.Name;
        if (plan.Payload is { } payload)
        {
            var answer = await call.Services.GetRequiredService<InProcessInputs>().AskAsync(
                new InputRequestDraft(agent.Id, agent.Name, run.ThreadId, run.Id, null, InputRequestKind.Secret, payload, null, null), InputTimeout, ct);
            var response = answer is { AnsweredBy: InputAnsweredBy.User } && answer.Response.ValueKind == JsonValueKind.Object
                ? answer.Response.Deserialize<SecretResponse>(OtomoJson.Options)
                : null;
            if (response is not { Provided: true })
            {
                return new { status = "declined", name };
            }
        }
        var info = secrets.List(run.ThreadId, agent.Id).FirstOrDefault(i => i.Name == name);
        if (info is null || !secrets.TryGet(run.ThreadId, agent.Id, name, out var value))
        {
            return new { status = "unavailable", name, reason = "The secret is no longer available: it expired or was forgotten. Ask again if you still need it." };
        }
        var sandbox = await call.Services.GetRequiredService<ISandboxManager>().GetSessionAsync(agent.Id, ct);
        var written = await SessionSecretFiles.WriteAsync(sandbox, run.ThreadId, new Dictionary<string, string> { [name] = value.Reveal() }, ct);
        var use = written.TryGetValue(name, out var path)
            ? $"Read it with `$(cat {path})`; from your next turn on it is also ${name}. "
            : "Your sandbox has no secrets folder yet; ask the user to restart the sandbox, then ask for the secret again. ";
        return new
        {
            status = plan.Available is null ? "provided" : "available",
            name,
            expiresAt = info.ExpiresAt,
            use = use + "You can't see the value; never print it, write it to other files or send it anywhere else.",
        };
    }

    private static async Task<object> PublishArtifactAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var request = ArtifactPublisher.Parse(call.Arguments);
        var outcome = await Artifacts.SandboxPublishing.PublishAsync(call.Services, caller.Identity.AgentId, caller.RunId, request, ct);
        return new { outcome.Result.ArtifactId, outcome.Result.VersionNumber, outcome.Result.Url, message = outcome.Summary };
    }

    // ---- user tools -------------------------------------------------------------------------------------------------

    private static async Task<object> ListAgentsAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var states = await db.AgentRuntimeStates.AsNoTracking().ToDictionaryAsync(s => s.AgentId, ct);
        var agents = await db.Agents.AsNoTracking().Where(a => a.ArchivedAt == null).OrderBy(a => a.Name).ToListAsync(ct);
        return agents.Select(a => new
        {
            id = a.Id,
            name = a.Name,
            description = a.Description,
            status = (states.GetValueOrDefault(a.Id)?.Status ?? AgentStatus.Idle).ToString(),
        }).ToList();
    }

    private static async Task<object> GetAgentAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var id = call.RequiredGuid("agentId");
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var version = await db.AgentVersions.AsNoTracking().FirstOrDefaultAsync(v => v.Id == agent.CurrentVersionId, ct);
        var state = await db.AgentRuntimeStates.AsNoTracking().FirstOrDefaultAsync(s => s.AgentId == id, ct);
        return new
        {
            id = agent.Id,
            name = agent.Name,
            description = agent.Description,
            status = (state?.Status ?? AgentStatus.Idle).ToString(),
            pendingInputs = state?.PendingInputCount ?? 0,
            model = version?.Config.Model.Primary?.ModelId,
            sandbox = version?.Config.Sandbox.Enabled ?? false,
            skills = version?.Config.SkillIds.Length ?? 0,
            mcpServers = version?.Config.McpServers.Length ?? 0,
        };
    }

    private static async Task<object> SendMessageAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var threads = call.Services.GetRequiredService<ThreadService>();
        var agentId = call.RequiredGuid("agentId");
        var text = call.String("text");
        if (string.IsNullOrWhiteSpace(text))
        {
            throw OtomoException.Validation("invalid_arguments", "'text' is required.");
        }
        var requestId = "mcp-" + Guid.CreateVersion7().ToString("N");
        SubmissionOutcome outcome;
        if (call.String("threadId") is { } threadText)
        {
            var threadId = Guid.TryParse(threadText, out var t) ? t : throw OtomoException.Validation("invalid_arguments", "'threadId' must be an ID.");
            var thread = await threads.RequireThreadAsync(threadId, ct);
            if (thread.AgentId != agentId)
            {
                throw OtomoException.Validation("invalid_arguments", "The thread belongs to another agent.");
            }
            outcome = await threads.SubmitAsync(threadId, requestId, text, (Guid[]?)null, SubmissionMode.Steer, ct);
        }
        else
        {
            outcome = await threads.CreateAndSubmitAsync(agentId, requestId, text, null, null, ct);
        }
        return new { threadId = outcome.ThreadId, runId = outcome.RunId };
    }

    private static async Task<object> GetThreadEntriesAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var threads = call.Services.GetRequiredService<ThreadService>();
        var storage = call.Services.GetRequiredService<IDurableStorage>();
        var threadId = call.RequiredGuid("threadId");
        await threads.RequireThreadAsync(threadId, ct);
        var after = call.Arguments.TryGetProperty("afterSeq", out var a) && a.TryGetInt64(out var seq) ? Math.Max(0, seq) : 0;
        var limit = call.Arguments.TryGetProperty("limit", out var l) && l.TryGetInt32(out var n) ? Math.Clamp(n, 1, 200) : 50;
        var entries = await storage.ReadEntriesAsync(threadId, after, limit, ct);
        return entries.Select(EntryDto.From).ToList();
    }

    private static async Task<object> ListInputRequestsAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var requests = await db.InputRequests.AsNoTracking().Where(r => r.Status == InputRequestStatus.Pending).OrderBy(r => r.CreatedAt).ToListAsync(ct);
        return requests.Select(r => new { id = r.Id, agentId = r.AgentId, threadId = r.ThreadId, kind = r.Kind.ToString(), payload = r.Payload, expiresAt = r.ExpiresAt }).ToList();
    }

    private static async Task<object> AnswerInputRequestAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var requestId = call.RequiredGuid("requestId");
        if (!call.Arguments.TryGetProperty("response", out var response) || response.ValueKind != JsonValueKind.Object)
        {
            throw OtomoException.Validation("invalid_arguments", "'response' must be an object.");
        }
        var result = await call.Services.GetRequiredService<IInputRequestService>().AnswerAsync(requestId, response, call.UserId, ct);
        return new { id = result.Request.Id, status = result.Request.Status.ToString() };
    }

    private static async Task<object> ListArtifactsAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var artifacts = await db.Artifacts.AsNoTracking().Where(a => a.ArchivedAt == null).OrderByDescending(a => a.CreatedAt).Take(200).ToListAsync(ct);
        return artifacts.Select(a => new { id = a.Id, title = a.Title, kind = a.Kind.ToString(), agentId = a.AgentId, threadId = a.ThreadId }).ToList();
    }

    private static async Task<object> GetArtifactAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var db = call.Services.GetRequiredService<OtomoDbContext>();
        var id = call.RequiredGuid("artifactId");
        var artifact = await db.Artifacts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct)
            ?? throw OtomoException.NotFound("artifact_not_found", "The artifact does not exist.");
        return new { id = artifact.Id, title = artifact.Title, kind = artifact.Kind.ToString(), agentId = artifact.AgentId, threadId = artifact.ThreadId, currentVersionId = artifact.CurrentVersionId };
    }
}
