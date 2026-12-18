using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Otomo.Runtime.Jobs;

/// <summary>What a prompt template is rendered with (spec 16 §4).</summary>
public sealed record JobTemplateContext
{
    /// <summary>The current time in the workspace's zone (<c>{{now}}</c>, <c>{{date}}</c>, <c>{{weekday}}</c>).</summary>
    public required DateTimeOffset Now { get; init; }

    public string JobName { get; init; } = "";

    /// <summary><c>cron</c>, <c>webhook</c> or <c>manual</c>.</summary>
    public string TriggerKind { get; init; } = "";

    /// <summary>A cron occurrence that fired late (spec 16 §6.1).</summary>
    public bool Missed { get; init; }

    /// <summary>When the previous job run ended, in the workspace's zone.</summary>
    public DateTimeOffset? LastRunAt { get; init; }

    /// <summary>The previous job run's status, lowercase.</summary>
    public string? LastRunStatus { get; init; }

    /// <summary>Values the user gave a manual run.</summary>
    public IReadOnlyDictionary<string, string> Variables { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The webhook body: parsed JSON (form fields become an object), or a JSON string for text bodies.</summary>
    public JsonNode? Payload { get; init; }

    /// <summary>The run has a webhook payload; <c>{{payload…}}</c> is known.</summary>
    public bool HasPayload { get; init; }
}

/// <summary>A rendered prompt and the placeholders that had no value (they render empty).</summary>
public sealed record RenderedPrompt(string Text, IReadOnlyList<string> Unknown);

/// <summary>
/// Prompt templates (spec 16 §4, JB-02): <c>{{name}}</c> placeholders, no logic, one pass (values are never rendered
/// again). <c>{{payload}}</c> and <c>{{payload.path}}</c> come from an untrusted webhook body (D16) and are always wrapped
/// in a <c>&lt;webhook_payload&gt;</c> block; <c>{{payload}}</c> is pretty-printed and cut at
/// <see cref="MaxPayloadChars"/> characters.
/// </summary>
public static partial class JobTemplate
{
    public const int MaxTemplateLength = 20_000;
    public const int MaxPayloadChars = 20_000;
    public const int MaxVariableValueLength = 10_000;
    public const string PayloadTag = "webhook_payload";

    /// <summary>Variables every run has.</summary>
    public static readonly IReadOnlyList<string> BuiltIns =
        ["now", "date", "weekday", "job.name", "trigger.kind", "trigger.missed", "lastRun.at", "lastRun.status"];

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Compact = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.\-]+)\s*\}\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$")]
    private static partial Regex VariableName();

    /// <summary>The distinct placeholder names in the template, in order of first use.</summary>
    public static IReadOnlyList<string> Placeholders(string? template) =>
        [.. Placeholder().Matches(template ?? "").Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The variables a user fills in for a manual run: placeholders that are neither built-in nor part of the payload, and
    /// look like a plain name (<c>topic</c>, <c>max_items</c>).
    /// </summary>
    public static IReadOnlyList<string> RunVariables(string? template) =>
        [.. Placeholders(template).Where(IsRunVariableName)];

    public static bool IsBuiltIn(string name) => BuiltIns.Contains(name, StringComparer.Ordinal);

    public static bool IsPayload(string name) => name == "payload" || name.StartsWith("payload.", StringComparison.Ordinal);

    /// <summary>A name a user may give a value: a plain name that is not built-in and not the payload.</summary>
    public static bool IsRunVariableName(string name) => !IsBuiltIn(name) && !IsPayload(name) && VariableName().IsMatch(name);

    public static RenderedPrompt Render(string? template, JobTemplateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var unknown = new List<string>();
        var text = Placeholder().Replace(template ?? "", match =>
        {
            var name = match.Groups[1].Value;
            var value = Resolve(name, context);
            if (value is null)
            {
                if (!unknown.Contains(name, StringComparer.Ordinal))
                {
                    unknown.Add(name);
                }
                return "";
            }
            return value;
        });
        return new RenderedPrompt(text, unknown);
    }

    private static string? Resolve(string name, JobTemplateContext c)
    {
        switch (name)
        {
            case "now":
                return c.Now.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            case "date":
                return c.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case "weekday":
                return c.Now.DayOfWeek.ToString();
            case "job.name":
                return c.JobName;
            case "trigger.kind":
                return c.TriggerKind;
            case "trigger.missed":
                return c.Missed ? "true" : "false";
            case "lastRun.at":
                return c.LastRunAt?.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture) ?? "";
            case "lastRun.status":
                return c.LastRunStatus ?? "";
        }
        if (IsPayload(name))
        {
            if (!c.HasPayload)
            {
                return null;
            }
            if (name == "payload")
            {
                return Wrap(PayloadText(c.Payload), path: null);
            }
            return PathValue(c.Payload, name["payload.".Length..]) is { } value ? Wrap(value, name["payload.".Length..]) : null;
        }
        return c.Variables.TryGetValue(name, out var variable) ? variable : null;
    }

    /// <summary>The whole payload: a text body as it is, JSON pretty-printed; cut at <see cref="MaxPayloadChars"/>.</summary>
    public static string PayloadText(JsonNode? payload)
    {
        var text = payload switch
        {
            null => "",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => payload.ToJsonString(Pretty),
        };
        return text.Length <= MaxPayloadChars
            ? text
            : string.Concat(text.AsSpan(0, MaxPayloadChars), $"\n[truncated: {text.Length - MaxPayloadChars} more characters]");
    }

    /// <summary>The value at a dot path (<c>issue.labels.0.name</c>): strings as they are, other values as compact JSON.</summary>
    public static string? PathValue(JsonNode? payload, string path)
    {
        var node = payload;
        foreach (var part in path.Split('.'))
        {
            node = node switch
            {
                JsonObject obj => obj.TryGetPropertyValue(part, out var child) ? child : null,
                JsonArray array when int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < array.Count => array[index],
                _ => null,
            };
            if (node is null)
            {
                return null;
            }
        }
        var text = node is JsonValue value && value.TryGetValue<string>(out var s) ? s : node!.ToJsonString(Compact);
        return text.Length <= MaxPayloadChars ? text : string.Concat(text.AsSpan(0, MaxPayloadChars), "[truncated]");
    }

    /// <summary>
    /// Delimits untrusted webhook data (D16). A closing tag inside the data is neutralized, so the data cannot end the block.
    /// </summary>
    public static string Wrap(string text, string? path)
    {
        ArgumentNullException.ThrowIfNull(text);
        var safe = text.Replace("</" + PayloadTag, "<\\/" + PayloadTag, StringComparison.OrdinalIgnoreCase);
        var open = path is null ? $"<{PayloadTag}>" : $"<{PayloadTag} path=\"{path}\">";
        return path is null ? $"{open}\n{safe}\n</{PayloadTag}>" : $"{open}{safe}</{PayloadTag}>";
    }

    /// <summary>Reads run variables from a JSON object: string values only, names checked, values cut to a maximum.</summary>
    public static Dictionary<string, string> ReadVariables(JsonObject? variables)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (variables is null)
        {
            return result;
        }
        foreach (var (name, node) in variables)
        {
            if (!IsRunVariableName(name) || node is null)
            {
                continue;
            }
            var value = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString(Compact);
            result[name] = value.Length <= MaxVariableValueLength ? value : value[..MaxVariableValueLength];
        }
        return result;
    }

    /// <summary>A short summary of the unknown placeholders for a warning.</summary>
    public static string DescribeUnknown(IReadOnlyList<string> unknown)
    {
        ArgumentNullException.ThrowIfNull(unknown);
        var builder = new StringBuilder();
        foreach (var name in unknown)
        {
            builder.Append(builder.Length == 0 ? "" : ", ").Append("{{").Append(name).Append("}}");
        }
        return builder.ToString();
    }
}
