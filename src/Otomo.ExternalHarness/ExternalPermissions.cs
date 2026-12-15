using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Runtime.Tools;

namespace Otomo.ExternalHarness;

/// <summary>
/// Claude Code's permission prompts as otomo approvals (spec 08 §6.4, EH-08). The CLI calls the otomo MCP tool
/// <see cref="ToolName"/> with the tool it wants to use; the agent's approval policy (block lists first) decides, and
/// "ask" becomes an approval request in the run's thread. The request IDs live in the run-scoped state doc
/// <see cref="Doc"/>, so a repeated prompt for the same tool use (after a restart) joins the same request instead of
/// asking twice, and the run's end cancels requests nobody waits for any more.
/// </summary>
public static class ExternalPermissions
{
    public const string ToolName = "permission_prompt";

    /// <summary>State doc, scope = run ID: tool use ID → request and decision.</summary>
    public const string Doc = "external.permissions";

    public const string Schema = """
        {
          "type": "object",
          "properties": {
            "tool_name": { "type": "string", "description": "The tool the CLI wants to use." },
            "input": { "type": "object", "description": "The tool's input." },
            "tool_use_id": { "type": "string", "description": "The CLI's ID of this tool use." }
          },
          "required": ["tool_name", "input"]
        }
        """;

    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "Read", "Glob", "Grep", "LS", "NotebookRead", "WebSearch", "WebFetch", "TodoWrite", "TodoRead", "Task", "ExitPlanMode",
    };

    /// <summary>
    /// The CLI's tool as approval rules see it: <c>cli.&lt;name&gt;</c>, its risk, and its approval key (the shell command
    /// of <c>Bash</c>, the path of file tools, the URL host of <c>WebFetch</c>).
    /// </summary>
    public static ToolDescriptor Describe(string toolName)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var risk = ReadOnlyTools.Contains(toolName) ? ToolRisk.ReadOnly
            : toolName.StartsWith("mcp__", StringComparison.Ordinal) ? ToolRisk.External
            : ToolRisk.Write;
        Func<JsonElement, string?>? key = toolName switch
        {
            "Bash" => args => Str(args, "command"),
            "Read" or "Edit" or "Write" or "MultiEdit" or "NotebookEdit" => args => Str(args, "file_path") ?? Str(args, "notebook_path"),
            "WebFetch" => args => Uri.TryCreate(Str(args, "url"), UriKind.Absolute, out var uri) ? uri.IdnHost : null,
            _ => null,
        };
        var descriptor = new ToolDescriptor(ExternalRunMapper.ToolPrefix + toolName, $"{toolName} (a tool of the agent's CLI)",
            JsonSerializer.SerializeToElement(new { type = "object" }), ToolSource.Builtin, risk, ToolReplay.Interrupted, ToolNeeds.None, key);
        return toolName == "Bash" ? descriptor with { KeyKind = ApprovalKeyKind.ShellCommand } : descriptor;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>What Claude Code expects from the permission prompt tool: allow with the (unchanged) input, or deny with a reason.</summary>
    public static object Allow(JsonElement input) => new AllowResult("allow", input);

    public static object Deny(string message) => new DenyResult("deny", message);

    public sealed record AllowResult(string Behavior, JsonElement UpdatedInput);

    public sealed record DenyResult(string Behavior, string Message);
}

/// <summary>The <see cref="ExternalPermissions.Doc"/> state doc.</summary>
public sealed record ExternalPermissionsDoc(Dictionary<string, ExternalPermission> Prompts);

/// <summary>One prompt: its approval request (null when the policy decided) and, once known, the decision.</summary>
public sealed record ExternalPermission(Guid? RequestId, bool? Allowed, string? Message);
