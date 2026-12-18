using System.Text.Json;

namespace Otomo.Runtime;

/// <summary>
/// The short text of what an agent is doing right now (<c>AgentRuntimeState.CurrentActivity</c>, spec 17 §5.1, §6.1),
/// derived from the latest step, tool call or input request of an active run.
/// </summary>
public static class AgentActivity
{
    public const string Thinking = "Thinking…";
    public const string WaitingForApproval = "Waiting for approval";
    public const string WaitingForAnswer = "Waiting for an answer";

    /// <summary>The longest activity text; longer ones are cut with an ellipsis.</summary>
    public const int MaxLength = 120;

    /// <summary>Argument names whose value says what a call works on, in order of preference.</summary>
    private static readonly string[] KeyArguments = ["command", "path", "url", "agent", "query", "pattern", "name"];

    /// <summary>"Running shell: npm test", "Running read_file: src/app.ts", "Running update_plan".</summary>
    public static string Describe(string toolName, JsonElement arguments)
    {
        ArgumentNullException.ThrowIfNull(toolName);
        var text = Key(arguments) is { } key ? $"Running {toolName}: {key}" : $"Running {toolName}";
        return Cut(text);
    }

    public static string Cut(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.Length <= MaxLength ? text : text[..(MaxLength - 1)].TrimEnd() + "…";
    }

    private static string? Key(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        foreach (var name in KeyArguments)
        {
            if (arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } s)
            {
                // The first line only: commands and queries can be long scripts.
                var line = s.Split('\n', 2)[0].Trim();
                return line.Length > 0 ? line : null;
            }
        }
        return null;
    }
}
