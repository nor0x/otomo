using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.Server.Preferences;

/// <summary>
/// Layout version 1 (spec 20: sidebar and overview) to version 2 (spec 23 §4.5: rail, room and board). <c>GET</c> upgrades
/// a stored v1 document; a v1 <c>PUT</c> from an older client is merged into the stored v2 document, replacing only
/// <c>home.widgets</c>, so an old app saving its defaults cannot erase the rail order or the room options.
/// </summary>
public static class LayoutUpgrader
{
    /// <summary>The <c>agentGrid</c> widget is retired in v2: the room replaces it.</summary>
    public const string RetiredWidget = "agentGrid";

    /// <summary>Rail shortcuts in their schema order.</summary>
    public static IReadOnlyList<string> Shortcuts { get; } = ["inbox", "library", "artifacts", "jobs", "knowledge", "skills", "usage", "logs"];

    public static IReadOnlyList<string> DefaultShortcuts { get; } = ["inbox", "library"];

    /// <summary>A layout of version 1 (any object whose <c>version</c> is 1).</summary>
    public static bool IsV1(JsonElement layout) =>
        layout.ValueKind == JsonValueKind.Object
        && layout.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number
        && version.TryGetInt32(out var number) && number == 1;

    /// <summary>
    /// A v1 document as v2: <c>rail.agentIds</c> are the pinned agents, <c>rail.shortcuts</c> are <c>inbox</c> and
    /// <c>library</c> followed by the v1 sidebar items that are valid shortcuts, the room has its defaults, and the widgets
    /// stay without <c>agentGrid</c> (the v2 default board when v1 had none).
    /// </summary>
    public static JsonElement Upgrade(JsonElement v1)
    {
        var sidebar = Object(v1, "sidebar");
        var shortcuts = new List<string>(DefaultShortcuts);
        foreach (var item in Strings(sidebar, "items"))
        {
            if (Shortcuts.Contains(item, StringComparer.Ordinal) && !shortcuts.Contains(item, StringComparer.Ordinal))
            {
                shortcuts.Add(item);
            }
        }
        var v2 = new JsonObject
        {
            ["version"] = 2,
            ["rail"] = new JsonObject
            {
                ["agentIds"] = new JsonArray([.. Strings(sidebar, "pinnedAgentIds").Distinct(StringComparer.OrdinalIgnoreCase).Select(id => (JsonNode?)id)]),
                ["expanded"] = false,
                ["shortcuts"] = new JsonArray([.. shortcuts.Select(s => (JsonNode?)s)]),
            },
            ["room"] = new JsonObject { ["showResting"] = false, ["board"] = true },
            ["home"] = new JsonObject
            {
                ["widgets"] = Widgets(v1) ?? DefaultWidgets(),
            },
        };
        return JsonSerializer.SerializeToElement(v2);
    }

    /// <summary>
    /// A v1 document saved by an older client, merged into the stored v2 one: only <c>home.widgets</c> (without
    /// <c>agentGrid</c>) is taken from it, and only when it has them.
    /// </summary>
    public static JsonElement MergeV1(JsonElement storedV2, JsonElement v1)
    {
        var merged = JsonNode.Parse(storedV2.GetRawText())!.AsObject();
        if (Widgets(v1) is { } widgets)
        {
            if (merged["home"] is not JsonObject home)
            {
                merged["home"] = home = [];
            }
            home["widgets"] = widgets;
        }
        return JsonSerializer.SerializeToElement(merged);
    }

    /// <summary>The v1 widgets without <c>agentGrid</c>, or null when the document has none.</summary>
    private static JsonArray? Widgets(JsonElement v1)
    {
        var home = Object(v1, "home");
        if (home is not { } h || !h.TryGetProperty("widgets", out var widgets) || widgets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var kept = widgets.EnumerateArray()
            .Where(w => !(w.ValueKind == JsonValueKind.Object && w.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String && type.GetString() == RetiredWidget))
            .Select(w => JsonNode.Parse(w.GetRawText()));
        return new JsonArray([.. kept]);
    }

    private static JsonArray DefaultWidgets() =>
        JsonNode.Parse(PreferenceSchemas.Default(PreferenceSchemas.Layout).GetProperty("home").GetProperty("widgets").GetRawText())!.AsArray();

    private static JsonElement? Object(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value : null;

    private static IEnumerable<string> Strings(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)
            : [];
}
