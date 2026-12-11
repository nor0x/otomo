using Otomo.Runtime.Tools;

namespace Otomo.Runtime.Approvals;

/// <summary>Decides whether a tool call may run (spec 15). The tool task's <c>gate</c> phase asks it.</summary>
public interface IApprovalGate
{
    ValueTask<ApprovalDecision> EvaluateAsync(ApprovalRequest request, CancellationToken ct);
}

public sealed record ApprovalRequest(ToolInvocation Invocation, ToolDescriptor Tool);

public abstract record ApprovalDecision
{
    private ApprovalDecision()
    {
    }

    public static ApprovalDecision Allowed { get; } = new Allow();

    public sealed record Allow : ApprovalDecision;

    public sealed record Deny(string Reason) : ApprovalDecision;

    /// <summary>The user must decide (spec 15 §5); handled once spec 15 adds input requests.</summary>
    public sealed record Ask(string Summary) : ApprovalDecision;
}

/// <summary>Allows every call. Registered until spec 15 replaces it with the policy gate (RT-07).</summary>
public sealed class AllowAllApprovalGate : IApprovalGate
{
    public ValueTask<ApprovalDecision> EvaluateAsync(ApprovalRequest request, CancellationToken ct) => ValueTask.FromResult(ApprovalDecision.Allowed);
}
