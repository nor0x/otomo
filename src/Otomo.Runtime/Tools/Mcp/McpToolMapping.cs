using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Otomo.Runtime.Tools.Mcp;

/// <summary>How MCP tools become agent tools (spec 13 §5.2, MC-04).</summary>
public static class McpToolMapping
{
    public const int MaxNameLength = 64;
    public const string Prefix = "mcp__";

    /// <summary>
    /// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>, sanitized to <c>[a-zA-Z0-9_-]</c>; names over 64 characters are cut and get
    /// <c>_&lt;6-char hash&gt;</c> of the original server and tool names, so different long names stay different.
    /// </summary>
    public static string ToolName(string serverName, string toolName)
    {
        ArgumentNullException.ThrowIfNull(serverName);
        ArgumentNullException.ThrowIfNull(toolName);
        var name = $"{Prefix}{Sanitize(serverName)}__{Sanitize(toolName)}";
        if (name.Length <= MaxNameLength)
        {
            return name;
        }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(serverName + "\0" + toolName)))[..6];
        return name[..(MaxNameLength - 7)] + "_" + hash;
    }

    public static string Sanitize(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        }
        return sb.Length == 0 ? "_" : sb.ToString();
    }

    public static string Description(string serverName, string? description) =>
        string.IsNullOrWhiteSpace(description) ? $"[{serverName}]" : $"[{serverName}] {description.Trim()}";

    /// <summary>
    /// Risk and replay from the tool's annotations: <c>readOnlyHint</c> → ReadOnly/Safe; <c>destructiveHint</c> →
    /// Destructive/Interrupted; <c>openWorldHint</c> → External; <c>idempotentHint</c> → replay Safe; no annotations →
    /// Write/Interrupted. Annotations come from the server and are untrusted: they only ever pick a risk, and approval
    /// rules and block lists apply to every risk (spec 15).
    /// </summary>
    public static (ToolRisk Risk, ToolReplay Replay) Classify(JsonElement? annotations)
    {
        static bool Hint(JsonElement a, string name) =>
            a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

        if (annotations is not { ValueKind: JsonValueKind.Object } a)
        {
            return (ToolRisk.Write, ToolReplay.Interrupted);
        }
        // Destructive wins over a contradicting read-only hint: the stricter reading is used.
        if (Hint(a, "destructiveHint"))
        {
            return (ToolRisk.Destructive, ToolReplay.Interrupted);
        }
        if (Hint(a, "readOnlyHint"))
        {
            return (ToolRisk.ReadOnly, ToolReplay.Safe);
        }
        var replay = Hint(a, "idempotentHint") ? ToolReplay.Safe : ToolReplay.Interrupted;
        return (Hint(a, "openWorldHint") ? ToolRisk.External : ToolRisk.Write, replay);
    }

    /// <summary>Whether an input schema is a JSON object schema (other tools are skipped).</summary>
    public static bool IsObjectSchema(JsonElement schema) =>
        schema.ValueKind == JsonValueKind.Object && schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "object";
}
