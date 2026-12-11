using System.Globalization;
using System.Text.Json;
using Otomo.Core;

namespace Otomo.Runtime.Tools.Builtin;

/// <summary>
/// <c>wait</c>: the tool task sleeps for the given minutes without holding a worker, then reports that it waited
/// (spec 06 §5.4).
/// </summary>
public sealed class WaitTool : ISleepingTool
{
    public const int MaxMinutes = 10_080;

    public ToolDescriptor Descriptor { get; } = new(
        BuiltinTools.Wait,
        "Pause for some minutes (1 to 10080) before continuing, e.g. to let a slow process finish before checking it again. " +
        "Nothing runs while you wait.",
        BuiltinTools.Schema("""
        {
          "type": "object",
          "properties": {
            "minutes": { "type": "integer", "minimum": 1, "maximum": 10080 },
            "reason": { "type": "string", "maxLength": 500 }
          },
          "required": ["minutes", "reason"],
          "additionalProperties": false
        }
        """),
        ToolSource.Builtin,
        ToolRisk.ReadOnly,
        ToolReplay.Safe,
        ToolNeeds.None);

    public ValueTask<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
        throw new InvalidOperationException("wait is a sleeping tool; the tool task calls BeginAsync and ResumeAsync.");

    public ValueTask<ToolSleep> BeginAsync(ToolInvocation invocation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var minutes = Math.Clamp(invocation.Arguments.GetProperty("minutes").GetInt32(), 1, MaxMinutes);
        var until = invocation.Host.Time.GetUtcNow().AddMinutes(minutes);
        return ValueTask.FromResult(new ToolSleep(until, [], JsonSerializer.SerializeToElement(minutes)));
    }

    public ValueTask<ToolResult> ResumeAsync(ToolInvocation invocation, ToolWake wake, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wake);
        var minutes = wake.Data is { ValueKind: JsonValueKind.Number } m ? m.GetInt32() : 0;
        return ValueTask.FromResult(ToolResult.Text(string.Create(CultureInfo.InvariantCulture, $"Waited {minutes} minutes.")));
    }
}
