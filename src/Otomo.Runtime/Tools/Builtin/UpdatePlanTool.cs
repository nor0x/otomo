using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary><c>update_plan</c>: replaces the thread's plan (<c>thread.plan</c>) and tells the UI (spec 06 §5.4).</summary>
public sealed class UpdatePlanTool : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        BuiltinTools.UpdatePlan,
        "Replace the plan for this conversation with a checklist. Use it for work with several steps: list the steps, " +
        "then update their status as you go (exactly one step in_progress at a time). The user sees the plan.",
        BuiltinTools.Schema("""
        {
          "type": "object",
          "properties": {
            "items": {
              "type": "array",
              "maxItems": 50,
              "items": {
                "type": "object",
                "properties": {
                  "text": { "type": "string", "minLength": 1, "maxLength": 500 },
                  "status": { "type": "string", "enum": ["pending", "in_progress", "done"] }
                },
                "required": ["text", "status"],
                "additionalProperties": false
              }
            }
          },
          "required": ["items"],
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None);

    public async ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var items = invocation.Arguments.GetProperty("items").EnumerateArray()
            .Select(i => new PlanItem(i.GetProperty("text").GetString() ?? "", ParseStatus(i.GetProperty("status").GetString())))
            .ToList();
        var host = invocation.Host;
        host.Tx.SetStateDoc(invocation.ThreadId, ThreadDocs.Plan, new PlanDoc(items, host.Time.GetUtcNow()));
        var thread = await host.Services.GetRequiredService<IRuntimeStore>().GetThreadAsync(invocation.ThreadId, ct);
        if (thread is not null)
        {
            ThreadEvents.EmitThreadUpdated(host.Tx, thread);
        }
        var done = items.Count(i => i.Status == PlanItemStatus.Done);
        return ToolResult.Text($"Plan updated: {items.Count} items, {done} done.");
    }

    private static PlanItemStatus ParseStatus(string? status) => status switch
    {
        "in_progress" => PlanItemStatus.InProgress,
        "done" => PlanItemStatus.Done,
        _ => PlanItemStatus.Pending,
    };
}
