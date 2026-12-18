using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Runtime.Tools;

namespace Otomo.Server.Orchestration;

/// <summary>
/// <c>get_delegation_result { runId }</c> (spec 17 §5.2): the status of a delegation the caller started (any of its runs), and
/// the child's final answer and artifacts once it completed. Runs the caller did not delegate are not found.
/// </summary>
public sealed class GetDelegationResultTool : IAgentTool
{
    public const string Name = "get_delegation_result";

    public ToolDescriptor Descriptor { get; } = new(
        Name,
        "Returns the status of a delegation you started with delegate_to_agent (mode async), and the other agent's final answer "
            + "and artifacts once it finished. Status is queued, running, waitingforinput, completed, failed or cancelled.",
        DelegationToolProvider.Schema("""
        {
          "type": "object",
          "properties": {
            "runId": { "type": "string", "description": "The runId delegate_to_agent returned." }
          },
          "required": ["runId"],
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None,
        args => DelegationToolProvider.StringArg(args, "runId"));

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!Guid.TryParse(DelegationToolProvider.StringArg(invocation.Arguments, "runId"), out var runId))
        {
            return ToolResult.Error("invalid_arguments", "Give the runId that delegate_to_agent returned.");
        }
        var services = invocation.Host.Services;
        var db = services.GetRequiredService<OtomoDbContext>();
        var child = await db.Runs.AsNoTracking()
            .Where(r => r.Id == runId && r.Origin == RunOrigin.Delegation && r.ParentRunId != null)
            .Join(db.Runs.AsNoTracking(), r => r.ParentRunId, p => p.Id, (r, p) => new { Run = r, ParentAgentId = p.AgentId })
            .Join(db.Agents.AsNoTracking(), x => x.Run.AgentId, a => a.Id, (x, a) => new { x.Run, x.ParentAgentId, a.Slug })
            .FirstOrDefaultAsync(ct);
        if (child is null || child.ParentAgentId != invocation.AgentId)
        {
            return ToolResult.Error("delegation_not_found", "There is no delegation of yours with this runId.");
        }
        var result = await DelegationResults.ReadAsync(services, runId, child.Slug, ct);
        return ToolResult.Json(result.ToJson());
    }
}
