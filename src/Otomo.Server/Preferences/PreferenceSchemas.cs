using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Otomo.Core;

namespace Otomo.Server.Preferences;

/// <summary>
/// The preference documents of spec 20 §4.1 (<c>appearance</c>, <c>chat</c>, <c>layout</c>) and spec 26 §4.6 (<c>home</c>): their JSON Schemas (embedded
/// from <c>Preferences/Schemas/</c>), their defaults and validation. Errors are keyed by the JSON pointer of the value that
/// failed, so clients and agents can find it.
/// </summary>
public static class PreferenceSchemas
{
    public const string Appearance = "appearance";
    public const string Chat = "chat";
    public const string Layout = "layout";
    public const string Home = "home";

    /// <summary>The largest document stored (a markdown widget holds at most 20,000 characters).</summary>
    public const int MaxDocumentBytes = 256 * 1024;

    public static IReadOnlyList<string> Keys { get; } = [Appearance, Chat, Layout, Home];

    private static readonly FrozenDictionary<string, (string Text, JsonSchema Schema)> Schemas = Keys.ToFrozenDictionary(k => k, Load);

    /// <summary>Layout version 1 (spec 20), still accepted from older clients (spec 23 §4.5).</summary>
    private static readonly (string Text, JsonSchema Schema) LayoutV1 = Load("layout-v1");

    /// <summary>Defaults returned while a user has not saved a document (and merged under appearance and chat).</summary>
    private static readonly FrozenDictionary<string, string> Defaults = new Dictionary<string, string>
    {
        [Appearance] = """{ "theme": "system", "accent": "violet", "density": "comfortable", "fontSize": 16, "codeTheme": "github", "chatWidth": "normal", "rightPanelWidth": 384, "avatarMotion": "auto", "avatarLook": "shaded", "avatarOutline": false, "appTheme": null }""",
        [Home] = """{ "designId": null, "phoneDesignId": null, "kiosk": { "hideRail": false } }""",
        [Chat] = """{ "enterToSend": true, "showReasoning": "collapsed", "toolCards": "compact", "defaultSubmitMode": "steer", "rightPanelDefault": "none" }""",
        [Layout] = """
        {
          "version": 2,
          "rail": { "agentIds": [], "expanded": false, "shortcuts": ["inbox", "library"] },
          "room": { "showResting": false, "board": true },
          "home": {
            "widgets": [
              { "id": "jobs", "type": "upcomingJobs", "size": "md" },
              { "id": "artifacts", "type": "pinnedArtifacts", "size": "md" },
              { "id": "usage", "type": "usage", "size": "sm" }
            ]
          }
        }
        """,
    }.ToFrozenDictionary();

    public static bool IsKnown(string key) => Schemas.ContainsKey(key);

    /// <summary>The schema text, or <c>404 unknown_preference</c>.</summary>
    public static string SchemaText(string key) => Get(key).Text;

    public static JsonElement Default(string key) => JsonElement.Parse(Defaults[Require(key)]);

    /// <summary>
    /// What a client sees: appearance, chat and home are the defaults with the stored properties over them (documents saved by
    /// an older version may miss newer properties); the layout is the stored document, upgraded to version 2 when it is
    /// version 1 (spec 23 §4.5).
    /// </summary>
    public static JsonElement Effective(string key, JsonElement? stored)
    {
        if (stored is not { ValueKind: JsonValueKind.Object } value)
        {
            return Default(key);
        }
        if (key == Layout)
        {
            return LayoutUpgrader.IsV1(value) ? LayoutUpgrader.Upgrade(value) : value.Clone();
        }
        var merged = JsonNode.Parse(Defaults[key])!.AsObject();
        foreach (var property in value.EnumerateObject())
        {
            merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
        return JsonSerializer.SerializeToElement(merged);
    }

    /// <summary>
    /// Schema errors (and the layout's unique widget ids) keyed by JSON pointer; empty when valid. A layout of version 1
    /// is checked against the version 1 schema.
    /// </summary>
    public static Dictionary<string, string[]> Validate(string key, JsonElement value)
    {
        var (_, schema) = key == Layout && LayoutUpgrader.IsV1(value) ? LayoutV1 : Get(key);
        var result = schema.Evaluate(value, new EvaluationOptions { OutputFormat = OutputFormat.List });
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (!result.IsValid)
        {
            foreach (var detail in (result.Details ?? []).Prepend(result))
            {
                if (detail.Errors is not { Count: > 0 } found)
                {
                    continue;
                }
                var path = Pointer(detail.InstanceLocation.ToString());
                foreach (var (keyword, message) in found)
                {
                    Add(errors, path, $"{message} ({keyword})");
                }
            }
            if (errors.Count == 0)
            {
                Add(errors, "/", "The document does not match the schema.");
            }
        }
        if (key == Layout && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("home", out var home) && home.ValueKind == JsonValueKind.Object
            && home.TryGetProperty("widgets", out var widgets) && widgets.ValueKind == JsonValueKind.Array)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var index = 0;
            foreach (var widget in widgets.EnumerateArray())
            {
                if (widget.ValueKind == JsonValueKind.Object && widget.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && !seen.Add(id.GetString()!))
                {
                    Add(errors, $"/home/widgets/{index}/id", $"Another widget already has the id '{id.GetString()}' (unique).");
                }
                index++;
            }
        }
        return errors.ToDictionary(e => e.Key, e => e.Value.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Throws <c>422 invalid_preference</c> with the errors when the document is not valid.</summary>
    public static void RequireValid(string key, JsonElement value)
    {
        if (value.GetRawText().Length > MaxDocumentBytes)
        {
            throw new OtomoException("preference_too_large", $"A preference document has at most {MaxDocumentBytes / 1024} KB.");
        }
        var errors = Validate(key, value);
        if (errors.Count > 0)
        {
            var error = new OtomoException("invalid_preference",
                $"The {key} document does not match its schema: {string.Join("; ", errors.Take(5).Select(e => $"{e.Key}: {e.Value[0]}"))}");
            error.Details["errors"] = errors;
            throw error;
        }
    }

    private static string Require(string key) =>
        IsKnown(key) ? key : throw OtomoException.NotFound("unknown_preference", $"There is no preference '{key}'. Known: {string.Join(", ", Keys)}.");

    private static (string Text, JsonSchema Schema) Get(string key) => Schemas[Require(key)];

    private static (string, JsonSchema) Load(string key)
    {
        using var stream = typeof(PreferenceSchemas).Assembly.GetManifestResourceStream($"Otomo.Server.Preferences.{key}.schema.json")
            ?? throw new InvalidOperationException($"The {key} preference schema is not embedded.");
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        return (text, JsonSchema.FromText(text));
    }

    private static string Pointer(string location) => location.Length == 0 ? "/" : location.StartsWith('/') ? location : "/" + location.TrimStart('#', '/');

    private static void Add(Dictionary<string, List<string>> errors, string path, string message)
    {
        if (!errors.TryGetValue(path, out var list))
        {
            errors[path] = list = [];
        }
        if (!list.Contains(message))
        {
            list.Add(message);
        }
    }
}
