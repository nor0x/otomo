using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Persistence;
using Otomo.Runtime;
using Otomo.Runtime.Approvals;
using Otomo.Runtime.Tools;

namespace Otomo.Server.Endpoints;

/// <summary>
/// A call to test against an agent's approval policy (spec 15 HL-10). <c>Config</c> is the editor's unsaved config; null
/// tests the current version. <c>Arguments</c> are the tool's JSON arguments (they give the approval key, e.g. the shell
/// command).
/// </summary>
public sealed record ApprovalTestRequest(string Tool, JsonElement? Arguments = null, AgentConfig? Config = null);

/// <summary>
/// The gate's decision: <c>Allow</c>, <c>Deny</c>, <c>Ask</c>, or <c>Auto</c> when the call would go to the auto-approver
/// (a model call the tester does not make). <c>Rule</c> is the matching pattern; <c>ToolKnown</c> is false for a tool
/// name no provider offers (then its risk is taken as <c>Write</c> and it has no approval key).
/// </summary>
public sealed record ApprovalTestResult(string Decision, string Reason, string? Rule, string? ApprovalKey, bool ToolKnown, ToolRisk Risk);

/// <summary>The approval pattern tester (spec 15 §7: "test pattern" box in the agent editor).</summary>
public static class ApprovalTestEndpoints
{
    public static void MapApprovalTestEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/agents/{id:guid}/approval-test", TestAsync).WithTags("Agents").WithName("Agents_ApprovalTest")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<Ok<ApprovalTestResult>> TestAsync(
        Guid id, ApprovalTestRequest request, OtomoDbContext db, IEnumerable<IToolProvider> providers, IRuntimeEnvironment environment, CancellationToken ct)
    {
        var name = request.Tool?.Trim() ?? "";
        if (name.Length is 0 or > 200)
        {
            throw OtomoException.Validation("invalid_tool", "Give the name of a tool.");
        }
        var arguments = request.Arguments ?? JsonSerializer.SerializeToElement(new { });
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            throw OtomoException.Validation("invalid_arguments", "The arguments must be a JSON object.");
        }
        var agent = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct)
            ?? throw OtomoException.NotFound("agent_not_found", "The agent does not exist.");
        var config = request.Config?.Normalize()
            ?? await db.AgentVersions.AsNoTracking().Where(v => v.Id == agent.CurrentVersionId).Select(v => v.Config).SingleAsync(ct);
        RequireValidPatterns("approval.allow", config.Approval.Allow);
        RequireValidPatterns("approval.block", config.Approval.Block);

        // Any tool a provider offers, enabled or not: the tester answers "what if", independent of the sandbox state.
        var context = new ToolProviderContext(id, config, environment);
        ToolDescriptor? descriptor = null;
        foreach (var provider in providers)
        {
            descriptor = (await provider.GetToolsAsync(context, ct)).Select(t => t.Descriptor).FirstOrDefault(d => d.Name == name);
            if (descriptor is not null)
            {
                break;
            }
        }
        var known = descriptor is not null;
        descriptor ??= new ToolDescriptor(name, "", JsonSerializer.SerializeToElement(new { type = "object" }),
            name.StartsWith("mcp__", StringComparison.Ordinal) ? ToolSource.Mcp : ToolSource.Builtin, ToolRisk.Write, ToolReplay.Interrupted, ToolNeeds.None);

        var auto = new DeferredAutoApprover();
        var gate = new PolicyApprovalGate(auto, NullLogger<PolicyApprovalGate>.Instance);
        var decision = await gate.EvaluateAsync(
            new ApprovalContext(id, Guid.Empty, Guid.Empty, config, descriptor, arguments, new CallerIdentity.Agent(id)), ct);
        var (kind, reason) = auto.Called
            ? ("Auto", "The auto-approver reviews this call: it can allow it or ask you, never deny it.")
            : (decision switch
            {
                GateDecision.Allow => "Allow",
                GateDecision.Deny => "Deny",
                _ => "Ask",
            }, decision.Reason);
        return TypedResults.Ok(new ApprovalTestResult(kind, reason, decision.Rule, descriptor.KeyOf(arguments), known, descriptor.Risk));
    }

    private static void RequireValidPatterns(string field, string[] patterns)
    {
        for (var i = 0; i < patterns.Length; i++)
        {
            if (ApprovalPattern.Parse(patterns[i], out var problem) is null)
            {
                var error = OtomoException.Validation("invalid_pattern", $"'{patterns[i]}': {problem}");
                error.Details["field"] = $"{field}[{i}]";
                throw error;
            }
        }
    }

    /// <summary>Records that the gate reached the auto-approver; the tester never makes the model call.</summary>
    private sealed class DeferredAutoApprover : IAutoApprover
    {
        public bool Called { get; private set; }

        public Task<AutoApproval> ReviewAsync(ApprovalContext ctx, string? approvalKey, CancellationToken ct)
        {
            Called = true;
            return Task.FromResult(new AutoApproval(false, "not reviewed"));
        }
    }
}
