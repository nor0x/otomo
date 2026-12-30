using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Persistence;
using Otomo.Runtime.Tasks;
using Otomo.Server.Orchestration;

namespace Otomo.Server.Mcp;

/// <summary>
/// The workspace-control tools of spec 17 §5.3, home tools included (spec 26 §6.10), on otomo's MCP server for agents with
/// <c>WorkspaceControl.Enabled</c>: external CLI agents get what native agents get. The gate sees each call with the
/// native descriptor (source <c>Workspace</c>), so every call asks except those D71 exempts (home drafts and reads), with
/// the same summary and preview on the card. Calls need one of the agent's active runs: the approval is asked there, and
/// <c>send_message</c> names it as the parent.
/// </summary>
internal static class McpWorkspaceTools
{
    public static readonly IReadOnlyList<OtomoMcpTool> Tools = [.. WorkspaceControl.Tools.Select(ToMcp)];

    public static bool OfferedTo(AgentConfig config, IServiceProvider services) => config.WorkspaceControl.Enabled;

    private static OtomoMcpTool ToMcp(WorkspaceTool tool)
    {
        var descriptor = new WorkspaceAgentTool(tool).Descriptor;
        return new OtomoMcpTool(descriptor.Name, descriptor.Description, descriptor.InputSchema, descriptor.Risk, ForAgents: true,
            async (call, ct) =>
            {
                if (ToolTaskDefinition.Validate(tool.Schema, call.Arguments) is { } problems)
                {
                    throw OtomoException.Validation("invalid_arguments", problems);
                }
                return await tool.Run(await CallAsync(call, ct), ct);
            })
        {
            Descriptor = descriptor,
            OfferedTo = OfferedTo,
            RequiresRun = true,
            Summarize = async (call, ct) =>
            {
                var what = await tool.Summarize(await CallAsync(call, ct), ct);
                var agentId = call.AgentIdentity.AgentId;
                var agent = await call.Services.GetRequiredService<OtomoDbContext>().Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);
                return agent is null ? what : $"{agent.Name} (@{agent.Slug}) wants to: {what}";
            },
            Preview = tool.Preview is { } preview ? async (call, ct) => await preview(await CallAsync(call, ct), ct) : null,
            Exempt = tool.Exempt is { } exempt ? async (call, ct) => await exempt(await CallAsync(call, ct), ct) : null,
            Refuse = tool.Refuse is { } refuse
                ? async (call, ct) => await refuse(await CallAsync(call, ct), ct) is { } r ? new OtomoMcpServer.GateRefusal(r.Code, r.Message) : null
                : null,
        };
    }

    /// <summary>The call as a workspace call of the agent's run (the handler has checked there is one).</summary>
    private static async Task<WorkspaceCall> CallAsync(OtomoMcpCall call, CancellationToken ct)
    {
        var caller = (OtomoMcpCaller.Agent)call.Caller;
        var runId = caller.RunId ?? throw OtomoException.Validation("run_required", $"This tool works only during one of your runs: send the run ID in {OtomoMcpServer.RunHeader}.");
        var threadId = await call.Services.GetRequiredService<OtomoDbContext>().Runs.AsNoTracking()
            .Where(r => r.Id == runId).Select(r => (Guid?)r.ThreadId).FirstOrDefaultAsync(ct)
            ?? throw OtomoException.NotFound("run_not_found", "The run does not exist.");
        return new WorkspaceCall(call.Services, WorkspaceCaller.ForAgent(caller.Identity.AgentId, runId, threadId) with { ApprovedPreview = call.ApprovedPreview },
            call.Arguments);
    }
}
