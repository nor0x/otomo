using System.Text.Json;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime.Tools;

namespace Otomo.Runtime.Approvals;

// The approval gate (spec 15 §5, §6.1). The tool task's gate phase asks it before every tool call; the otomo MCP server
// asks it for calls made with an agent identity (spec 13 §6.5).

/// <summary>Who makes a tool call. Agents are gated; a user's own calls (e.g. through <c>/mcp</c>) are trusted.</summary>
public abstract record CallerIdentity
{
    private CallerIdentity()
    {
    }

    public sealed record Agent(Guid AgentId) : CallerIdentity;

    public sealed record User(Guid UserId) : CallerIdentity;
}

/// <summary>
/// A call to decide on. <see cref="ThreadAllow"/> holds the thread's remembered allow patterns (<c>thread.approvals</c>);
/// the caller loads them, so the gate itself does no I/O apart from the auto-approver.
/// </summary>
public sealed record ApprovalContext(
    Guid AgentId,
    Guid ThreadId,
    Guid RunId,
    AgentConfig Config,
    ToolDescriptor Tool,
    JsonElement Arguments,
    CallerIdentity Caller)
{
    public IReadOnlyList<string> ThreadAllow { get; init; } = [];

    /// <summary>
    /// Set when a workspace-control tool says this call needs no approval (<see cref="IApprovalExemption"/>, D71): the
    /// reason. Only rule 2 is waived.
    /// </summary>
    public string? Exemption { get; init; }
}

/// <summary>The gate's answer. <see cref="Reason"/> is shown to the user; <see cref="Rule"/> names the matching pattern.</summary>
public abstract record GateDecision(string Reason, string? Rule)
{
    public sealed record Allow(string Reason, string? Rule = null) : GateDecision(Reason, Rule);

    public sealed record Deny(string Reason, string? Rule = null) : GateDecision(Reason, Rule);

    public sealed record Ask(string Reason, string? Rule = null) : GateDecision(Reason, Rule);
}

public interface IApprovalGate
{
    Task<GateDecision> EvaluateAsync(ApprovalContext ctx, CancellationToken ct);
}

/// <summary>The auto-approver's verdict: it may allow a call or hand it to the user, never deny it (spec 15 §6.1).</summary>
public sealed record AutoApproval(bool Allow, string Reason);

/// <summary>Reviews a call for <see cref="ApprovalMode.Auto"/> (spec 15 §6.1 rule 5).</summary>
public interface IAutoApprover
{
    Task<AutoApproval> ReviewAsync(ApprovalContext ctx, string? approvalKey, CancellationToken ct);
}

/// <summary>
/// Evaluates the agent's <see cref="ApprovalPolicy"/> in the order of spec 15 §6.1; the first rule that applies decides:
/// block list → workspace-control tools of agents → per-tool override → allow lists (agent and thread) → mode.
/// The block list and the workspace-control rule apply in every mode (D16).
/// </summary>
public sealed class PolicyApprovalGate(IAutoApprover autoApprover, ILogger<PolicyApprovalGate> log) : IApprovalGate
{
    public async Task<GateDecision> EvaluateAsync(ApprovalContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var tool = ctx.Tool;
        var policy = ctx.Config.Approval;
        var key = tool.KeyOf(ctx.Arguments);

        // 1. Block list, in every mode.
        if (ApprovalMatcher.FindBlock(ApprovalMatcher.ParseAll(policy.Block), tool.Name, key, tool.KeyKind) is { } blocked)
        {
            return new GateDecision.Deny($"Blocked by rule {blocked.Rule}", blocked.Rule);
        }

        // 2. Workspace-control tools (and tools marked AlwaysAsk) always ask when an agent calls them, except calls the
        //    tool exempts (D71: home drafts), which run unless the user set the tool to always ask.
        if (tool.Source == ToolSource.Workspace && ctx.Caller is CallerIdentity.Agent)
        {
            if (ctx.Exemption is { } exempt)
            {
                return ctx.Config.Tools.Overrides.TryGetValue(tool.Name, out var own) && own == ToolApprovalOverride.AlwaysAsk
                    ? new GateDecision.Ask("Tool setting: always ask before this tool runs.")
                    : new GateDecision.Allow(exempt);
            }
            return new GateDecision.Ask("Workspace-control tools always need your approval.");
        }
        if (tool.AlwaysAsk && ctx.Caller is CallerIdentity.Agent)
        {
            return new GateDecision.Ask("This tool always needs your approval.");
        }

        // 3. Per-tool override, else the source's default (an MCP server's DefaultApproval).
        var setting = ctx.Config.Tools.Overrides.TryGetValue(tool.Name, out var o) && o != ToolApprovalOverride.Inherit ? o : tool.DefaultApproval;
        switch (setting)
        {
            case ToolApprovalOverride.AlwaysAsk:
                return new GateDecision.Ask("Tool setting: always ask before this tool runs.");
            case ToolApprovalOverride.NeverAsk:
                return new GateDecision.Allow("Tool setting: never ask for this tool.");
        }

        // 4. Allow lists: the agent's and the thread's remembered rules.
        var allow = ApprovalMatcher.ParseAll([.. policy.Allow, .. ctx.ThreadAllow]);
        if (ApprovalMatcher.FindAllow(allow, tool.Name, key, tool.KeyKind) is { } allowed)
        {
            return new GateDecision.Allow($"Allowed by rule {allowed.Rule}", allowed.Rule);
        }

        // 5. The mode.
        if (policy.Mode == ApprovalMode.Never)
        {
            return new GateDecision.Allow("Approval mode: never ask.");
        }
        if (tool.Risk == ToolRisk.ReadOnly)
        {
            return new GateDecision.Allow("Read-only tools run without approval.");
        }
        if (policy.Mode == ApprovalMode.Ask)
        {
            return new GateDecision.Ask($"Policy: ask before {RiskText(tool.Risk)} tools.");
        }
        try
        {
            var review = await autoApprover.ReviewAsync(ctx, key, ct);
            return review.Allow
                ? new GateDecision.Allow("Auto-approved: " + review.Reason)
                : new GateDecision.Ask("The auto-approver asks you: " + review.Reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "The auto-approver failed for tool {Tool}; asking the user", tool.Name);
            return new GateDecision.Ask("The auto-approver could not decide, so you are asked.");
        }
    }

    private static string RiskText(ToolRisk risk) => risk switch
    {
        ToolRisk.Write => "write",
        ToolRisk.External => "external",
        ToolRisk.Destructive => "destructive",
        _ => "read-only",
    };
}

/// <summary>Allows every call. Only for tests of the runtime that are not about approvals.</summary>
public sealed class AllowAllApprovalGate : IApprovalGate
{
    public Task<GateDecision> EvaluateAsync(ApprovalContext ctx, CancellationToken ct) =>
        Task.FromResult<GateDecision>(new GateDecision.Allow("All calls are allowed."));
}
