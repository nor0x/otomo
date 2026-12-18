using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Otomo.Server.Home;

/// <summary>A built-in block (spec 26 §5.4): its name, what it shows, the home data it reads and its option schema.</summary>
public sealed record HomeBlockInfo(string Name, string Title, string Description, IReadOnlyList<string> Data, JsonElement Options)
{
    internal JsonSchema Schema { get; init; } = null!;

    /// <summary>The option names the block takes (the keys of its schema's properties).</summary>
    public IReadOnlySet<string> OptionNames { get; init; } = FrozenSet<string>.Empty;
}

/// <summary>
/// What designs can use (spec 26 §5.4, §5.5, §8.2): the built-in blocks, the Liquid tags and filters of <c>homeApi</c> 1,
/// the template allow-list and sample home data. Embedded from <c>Home/Catalog/</c>.
/// </summary>
public static class HomeCatalog
{
    /// <summary>Attributes every block takes besides its options.</summary>
    public static readonly FrozenSet<string> CommonBlockAttributes = FrozenSet.Create(StringComparer.Ordinal, "type", "title", "frame", "class", "id", "style");

    /// <summary>Liquid tags of <c>homeApi</c> 1, with their closing and branch tags.</summary>
    public static readonly FrozenSet<string> Tags = FrozenSet.Create(StringComparer.Ordinal,
        "if", "elsif", "else", "endif", "unless", "endunless", "case", "when", "endcase", "for", "endfor", "break", "continue",
        "assign", "capture", "endcapture", "comment", "endcomment", "raw", "endraw");

    /// <summary>The standard Liquid filters that Fluid and liquidjs both have, plus otomo's own (spec 26 §5.5).</summary>
    public static readonly FrozenSet<string> StandardFilters = FrozenSet.Create(StringComparer.Ordinal,
        "abs", "append", "at_least", "at_most", "capitalize", "ceil", "compact", "concat", "date", "default", "divided_by", "downcase",
        "escape", "escape_once", "first", "floor", "join", "last", "lstrip", "map", "minus", "modulo", "newline_to_br", "plus", "prepend",
        "remove", "remove_first", "replace", "replace_first", "reverse", "round", "rstrip", "size", "slice", "sort", "sort_natural",
        "split", "strip", "strip_html", "strip_newlines", "times", "truncate", "truncatewords", "uniq", "upcase", "url_decode",
        "url_encode", "where");

    /// <summary>otomo's filters, implemented by the server renderer and the SPA (HD-07).</summary>
    public static readonly FrozenSet<string> OtomoFilters = FrozenSet.Create(StringComparer.Ordinal,
        "relative_time", "duration", "status_label", "number_short", "money", "agent");

    public static readonly FrozenSet<string> Filters = StandardFilters.Concat(OtomoFilters).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>The home data scopes (spec 26 §5.3).</summary>
    public static readonly IReadOnlyList<string> Scopes =
        ["user", "workspace", "now", "agents", "inbox", "threads", "delegations", "jobs", "artifacts", "knowledge", "prompts", "usage"];

    private static readonly Lazy<FrozenDictionary<string, HomeBlockInfo>> BlockList = new(LoadBlocks);
    private static readonly Lazy<JsonElement> AllowListValue = new(() => JsonElement.Parse(Read("template-allowlist")));
    private static readonly Lazy<JsonElement> SampleValue = new(() => JsonElement.Parse(Read("sample-data")));

    public static IReadOnlyDictionary<string, HomeBlockInfo> Blocks => BlockList.Value;

    /// <summary>The template allow-list (<c>template-allowlist.json</c>), shared with the SPA.</summary>
    public static JsonElement AllowList => AllowListValue.Value;

    /// <summary>Sample home data for checks and previews without live data.</summary>
    public static JsonElement SampleData => SampleValue.Value;

    private static FrozenDictionary<string, HomeBlockInfo> LoadBlocks()
    {
        var root = JsonNode.Parse(Read("blocks"))!.AsObject();
        var defs = root["$defs"]!;
        var result = new Dictionary<string, HomeBlockInfo>(StringComparer.Ordinal);
        foreach (var node in root["blocks"]!.AsArray())
        {
            var block = node!.AsObject();
            // Each option schema gets the shared $defs, so its references resolve on their own.
            var options = block["options"]!.DeepClone().AsObject();
            options["$defs"] = defs.DeepClone();
            var json = JsonSerializer.SerializeToElement(options);
            var name = block["name"]!.GetValue<string>();
            result[name] = new HomeBlockInfo(
                name,
                block["title"]!.GetValue<string>(),
                block["description"]!.GetValue<string>(),
                [.. block["data"]!.AsArray().Select(d => d!.GetValue<string>())],
                json)
            {
                Schema = JsonSchema.FromText(json.GetRawText()),
                OptionNames = options["properties"] is JsonObject properties
                    ? properties.Select(p => p.Key).ToFrozenSet(StringComparer.Ordinal)
                    : FrozenSet<string>.Empty,
            };
        }
        return result.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static string Read(string name)
    {
        using var stream = typeof(HomeCatalog).Assembly.GetManifestResourceStream($"Otomo.Server.Home.Catalog.{name}.json")
            ?? throw new InvalidOperationException($"Home/Catalog/{name}.json is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
