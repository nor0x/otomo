using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.Runtime.SessionSecrets;

/// <summary>
/// Replaces session secret values in text with <c>[secret:NAME]</c> (spec 30 §6.6): before tool output, MCP results, CLI
/// events, logs and errors are stored, streamed or shown.
/// </summary>
public interface ISecretRedactor
{
    /// <summary>Redacts the secrets of one thread (all its agents).</summary>
    string Redact(Guid threadId, string text);

    /// <summary>Redacts the secrets of one thread in every string (and property name) of <paramref name="json"/>.</summary>
    JsonElement Redact(Guid threadId, JsonElement json);

    /// <summary>Redacts every session secret of the process: for logs and sandbox output that belong to no one thread.</summary>
    string RedactAll(string text);
}

/// <summary>A text that stands for a secret's value, and the name it is replaced with.</summary>
public sealed record SecretPattern(string Text, string Name);

/// <summary>The patterns of a value and their replacement (spec 30 §6.6).</summary>
public static class SecretRedaction
{
    /// <summary>Raw values shorter than this are not replaced: they would garble ordinary output and hide nothing.</summary>
    public const int MinRawLength = 4;

    /// <summary>Encoded forms shorter than this are not replaced, for the same reason.</summary>
    public const int MinEncodedLength = 8;

    private static readonly JavaScriptEncoder[] JsonEncoders = [JavaScriptEncoder.Default, JavaScriptEncoder.UnsafeRelaxedJsonEscaping];

    /// <summary>
    /// The texts that stand for <paramref name="value"/>: the raw value and, from <paramref name="minRedactableLength"/>
    /// characters, its JSON-escaped, base64 (three alignments, so a value inside a longer encoded text is found too),
    /// base64url, URL-encoded and hex forms and each line of a multi-line value. Longest first.
    /// </summary>
    public static IReadOnlyList<string> PatternsOf(string value, int minRedactableLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        var patterns = new HashSet<string>(StringComparer.Ordinal);
        if (value.Length >= MinRawLength)
        {
            patterns.Add(value);
        }
        if (value.Length >= Math.Max(minRedactableLength, 1))
        {
            foreach (var encoder in JsonEncoders)
            {
                patterns.Add(JsonEncodedText.Encode(value, encoder).Value);
            }
            var bytes = Encoding.UTF8.GetBytes(value);
            var standard = Convert.ToBase64String(bytes);
            patterns.Add(standard);
            patterns.Add(standard.TrimEnd('='));
            patterns.Add(Url(standard).TrimEnd('='));
            for (var offset = 0; offset < 3; offset++)
            {
                if (StableBase64(bytes, offset) is { Length: >= MinEncodedLength } part)
                {
                    patterns.Add(part);
                    patterns.Add(Url(part));
                }
            }
            patterns.Add(Uri.EscapeDataString(value));
            patterns.Add(WebUtility.UrlEncode(value));
            patterns.Add(Convert.ToHexString(bytes));
            patterns.Add(Convert.ToHexStringLower(bytes));
            foreach (var line in value.Split('\n'))
            {
                var trimmed = line.TrimEnd('\r');
                if (trimmed.Length >= minRedactableLength && trimmed.Length < value.Length)
                {
                    patterns.Add(trimmed);
                }
            }
        }
        return [.. patterns.Where(p => p.Length >= MinRawLength).OrderByDescending(p => p.Length).ThenBy(p => p, StringComparer.Ordinal)];
    }

    /// <summary>
    /// The part of the base64 text of <paramref name="value"/> that doesn't depend on what comes before or after it, when it
    /// starts <paramref name="offset"/> bytes into a 3-byte group: whole groups of value bytes only.
    /// </summary>
    private static string StableBase64(byte[] value, int offset)
    {
        var padded = new byte[offset + value.Length];
        value.CopyTo(padded, offset);
        var encoded = Convert.ToBase64String(padded);
        var start = offset == 0 ? 0 : 4;
        var end = (offset + value.Length) / 3 * 4;
        return end > start ? encoded[start..end] : "";
    }

    private static string Url(string base64) => base64.Replace('+', '-').Replace('/', '_');

    /// <summary>Replaces every pattern (longest first) with <c>[secret:NAME]</c>; the same instance when nothing matched.</summary>
    public static string Apply(string text, IReadOnlyList<SecretPattern> patterns)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(patterns);
        var result = text;
        foreach (var pattern in patterns)
        {
            if (result.Contains(pattern.Text, StringComparison.Ordinal))
            {
                result = result.Replace(pattern.Text, SessionSecretText.Marker(pattern.Name), StringComparison.Ordinal);
            }
        }
        return result;
    }

    /// <summary>Applies <see cref="Apply(string, IReadOnlyList{SecretPattern})"/> to every string and property name.</summary>
    public static JsonElement Apply(JsonElement json, IReadOnlyList<SecretPattern> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        if (patterns.Count == 0 || json.ValueKind is JsonValueKind.Undefined)
        {
            return json;
        }
        // Walked string by string: the raw text may escape characters (e.g. "+" as \u002B) differently than the patterns.
        var changed = false;
        var node = Walk(JsonNode.Parse(json.GetRawText()), patterns, ref changed);
        return changed ? JsonSerializer.SerializeToElement(node) : json;
    }

    private static JsonNode? Walk(JsonNode? node, IReadOnlyList<SecretPattern> patterns, ref bool changed)
    {
        switch (node)
        {
            case JsonObject obj:
                {
                    var copy = new JsonObject();
                    foreach (var (name, value) in obj.ToList())
                    {
                        obj.Remove(name);
                        var key = Apply(name, patterns);
                        changed |= !ReferenceEquals(key, name);
                        // Two names that redact to the same text: the later one keeps a suffix, so nothing is lost.
                        while (copy.ContainsKey(key))
                        {
                            key += "_";
                        }
                        copy[key] = Walk(value, patterns, ref changed);
                    }
                    return copy;
                }
            case JsonArray array:
                {
                    var items = array.ToList();
                    array.Clear();
                    var walked = new JsonArray();
                    foreach (var item in items)
                    {
                        walked.Add(Walk(item, patterns, ref changed));
                    }
                    return walked;
                }
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                {
                    var text = value.GetValue<string>();
                    var redacted = Apply(text, patterns);
                    changed |= !ReferenceEquals(redacted, text);
                    return JsonValue.Create(redacted);
                }
            default:
                return node;
        }
    }
}

public static class SecretRedactorExtensions
{
    /// <summary>The result with every text and JSON content redacted; the same instance when nothing matched.</summary>
    public static Otomo.Runtime.Tools.ToolResult Redact(this ISecretRedactor redactor, Guid threadId, Otomo.Runtime.Tools.ToolResult result)
    {
        ArgumentNullException.ThrowIfNull(redactor);
        ArgumentNullException.ThrowIfNull(result);
        var changed = false;
        var content = new List<Otomo.Core.Entries.ToolContent>(result.Content.Count);
        foreach (var item in result.Content)
        {
            var text = item.Text is null ? null : redactor.Redact(threadId, item.Text);
            var json = item.Json is { } j ? redactor.Redact(threadId, j) : (JsonElement?)null;
            var same = ReferenceEquals(text, item.Text) && (item.Json is null || json!.Value.GetRawText() == item.Json.Value.GetRawText());
            changed |= !same;
            content.Add(same ? item : item with { Text = text, Json = json });
        }
        return changed ? result with { Content = content } : result;
    }
}
