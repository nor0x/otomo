using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Runtime.Tools;

namespace Otomo.Server.Orchestration;

/// <summary>
/// Offers the delegation tools (spec 17 §5.2) to agents with <c>Delegation.Enabled</c>. Their descriptions list the agents
/// the caller may delegate to (slug and description), so the model can choose.
/// </summary>
public sealed class DelegationToolProvider(DelegationDirectory directory) : IToolProvider
{
    /// <summary>Agents listed in a tool description; the rest are found with <c>get_agent_status</c>.</summary>
    public const int MaxListedAgents = 30;

    private const int MaxListedDescription = 200;

    public async ValueTask<IReadOnlyList<IAgentTool>> GetToolsAsync(ToolProviderContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (!ctx.Config.Delegation.Enabled)
        {
            return [];
        }
        var agents = await directory.ListAsync(ctx.AgentId, ctx.Config.Delegation, ct);
        var listing = Listing(agents);
        IAgentTool[] tools = [new GetAgentStatusTool(listing), new DelegateToAgentTool(listing), new GetDelegationResultTool()];
        // Another agent's sandbox only for agents listed explicitly: "any agent" does not count (spec 17 §5.2).
        return ctx.Config.Delegation.AllowedAgentIds.Length > 0 ? [.. tools, new ExecInAgentSandboxTool()] : tools;
    }

    /// <summary>The "agents you can delegate to" part of the tool descriptions.</summary>
    public static string Listing(IReadOnlyList<DelegatableAgent> agents)
    {
        ArgumentNullException.ThrowIfNull(agents);
        if (agents.Count == 0)
        {
            return "There are no agents you can delegate to right now.";
        }
        var sb = new StringBuilder("Agents you can delegate to:");
        foreach (var a in agents.Take(MaxListedAgents))
        {
            var description = Cut(a.Agent.Description.ReplaceLineEndings(" ").Trim(), MaxListedDescription);
            sb.Append(CultureInfo.InvariantCulture, $"\n- {a.Agent.Slug} ({a.Agent.Name}){(description.Length > 0 ? ": " + description : "")}");
        }
        if (agents.Count > MaxListedAgents)
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n- … and {agents.Count - MaxListedAgents} more (call get_agent_status for all).");
        }
        return sb.ToString();
    }

    internal static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    internal static JsonElement Schema(string json) => JsonElement.Parse(json);

    internal static string? StringArg(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// <c>get_agent_status { agent? }</c> (spec 17 §5.2): without <c>agent</c>, all agents the caller may delegate to with name,
/// slug, description and status; with it, that one agent's status. Agents the caller may not delegate to are not shown.
/// </summary>
public sealed class GetAgentStatusTool(string listing) : IAgentTool
{
    public const string Name = "get_agent_status";

    public ToolDescriptor Descriptor { get; } = new(
        Name,
        "Shows the agents you can delegate work to, with their status (idle, running, waiting for input) and what they are doing. "
            + "Give `agent` (a slug) for one agent.\n\n" + listing,
        DelegationToolProvider.Schema("""
        {
          "type": "object",
          "properties": {
            "agent": { "type": "string", "description": "Optional: the slug of one agent." }
          },
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None,
        args => DelegationToolProvider.StringArg(args, "agent"));

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var directory = invocation.Host.Services.GetRequiredService<DelegationDirectory>();
        var settings = invocation.Config.Delegation;
        var slug = DelegationToolProvider.StringArg(invocation.Arguments, "agent");
        if (string.IsNullOrWhiteSpace(slug))
        {
            var agents = await directory.ListAsync(invocation.AgentId, settings, ct);
            return ToolResult.Json(new { agents = agents.Select(Describe).ToList() });
        }
        var agent = await directory.FindAsync(invocation.AgentId, settings, slug, ct);
        return agent is null
            ? ToolResult.Error("agent_not_found", $"There is no agent '{DelegationDirectory.NormalizeSlug(slug)}' you can delegate to. Call get_agent_status without arguments for the list.")
            : ToolResult.Json(Describe(agent));
    }

    private static object Describe(DelegatableAgent a) => new
    {
        slug = a.Agent.Slug,
        name = a.Agent.Name,
        description = a.Agent.Description,
        status = (a.State?.Status ?? AgentStatus.Idle).ToString(),
        currentActivity = a.State?.CurrentActivity,
        activeRuns = a.State?.ActiveRunCount ?? 0,
        pendingInputs = a.State?.PendingInputCount ?? 0,
        lastActivityAt = a.State?.LastActivityAt,
    };
}
