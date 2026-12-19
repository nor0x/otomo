using System.Text.Json;
using System.Text.Json.Nodes;

namespace Otomo.OpenUi;

/// <summary>
/// The part of a JSON Schema fragment the validator reads (lang-core parser/validation.ts): type, enum, const,
/// properties, required, items, default, $ref and anyOf/oneOf/allOf. Data <c>$ref</c>s are inlined when the library
/// is compiled, so only component refs and self-references remain.
/// </summary>
internal sealed class JsonSchemaNode
{
    public string? Type { get; init; }
    public IReadOnlyList<object?>? Enum { get; init; }
    public bool HasConst { get; init; }
    public object? Const { get; init; }
    public IReadOnlyList<KeyValuePair<string, JsonSchemaNode?>>? Properties { get; init; }
    public IReadOnlyList<string> Required { get; init; } = [];
    public JsonSchemaNode? Items { get; init; }
    public bool HasDefault { get; init; }
    public object? Default { get; init; }
    public string? Ref { get; init; }
    public IReadOnlyList<JsonSchemaNode?>? AnyOf { get; init; }
    public bool HasAllOf { get; init; }

    /// <summary>A <c>$ref</c>, <c>anyOf</c>, <c>oneOf</c> or <c>allOf</c>: shapes a plain value is not checked against.</summary>
    public bool IsComposite => Ref is not null || AnyOf is not null || HasAllOf;

    public string? RefName => Ref?.Split('/')[^1];

    /// <summary>The schema of a property, or null when absent.</summary>
    public JsonSchemaNode? Property(string key)
    {
        if (Properties is null)
        {
            return null;
        }
        foreach (var (k, v) in Properties)
        {
            if (k == key)
            {
                return v;
            }
        }
        return null;
    }

    /// <summary>Reads a schema, inlining data <c>$ref</c>s from <paramref name="defs"/> (a self-reference stays a ref).</summary>
    public static JsonSchemaNode? From(JsonNode? node, IReadOnlyDictionary<string, JsonNode?> defs, RefChain? inlining = null)
    {
        if (node is not JsonObject obj)
        {
            return null;
        }
        if (obj["$ref"] is JsonValue refValue && refValue.TryGetValue<string>(out var reference)
            && defs.TryGetValue(reference, out var body) && inlining?.Contains(reference) != true)
        {
            // The body, with the keys beside the $ref (a default) on top.
            var merged = body is JsonObject b ? (JsonObject)b.DeepClone() : [];
            foreach (var (key, value) in obj)
            {
                if (key != "$ref")
                {
                    merged[key] = value?.DeepClone();
                }
            }
            return From(merged, defs, new RefChain(reference, inlining));
        }
        var anyOf = obj["anyOf"] as JsonArray ?? obj["oneOf"] as JsonArray;
        var properties = obj["properties"] as JsonObject;
        return new JsonSchemaNode
        {
            Type = obj["type"] is JsonValue t && t.TryGetValue<string>(out var type) ? type : null,
            Enum = obj["enum"] is JsonArray e ? [.. e.Select(ToValue)] : null,
            HasConst = obj.ContainsKey("const"),
            Const = ToValue(obj["const"]),
            Properties = properties is null ? null : [.. properties.Select(p => new KeyValuePair<string, JsonSchemaNode?>(p.Key, From(p.Value, defs, inlining)))],
            Required = obj["required"] is JsonArray r ? [.. r.Select(x => x?.GetValue<string>() ?? "")] : [],
            Items = obj["items"] is JsonObject items ? From(items, defs, inlining) : null,
            HasDefault = obj.ContainsKey("default"),
            Default = ToValue(obj["default"]),
            Ref = obj["$ref"] is JsonValue rv && rv.TryGetValue<string>(out var r2) ? r2 : null,
            AnyOf = anyOf is null ? null : [.. anyOf.Select(x => From(x, defs, inlining))],
            HasAllOf = obj.ContainsKey("allOf"),
        };
    }

    /// <summary>A JSON value as an OpenUI value (numbers as double, objects and arrays as dictionaries and lists).</summary>
    public static object? ToValue(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => o.ToDictionary(p => p.Key, p => ToValue(p.Value), StringComparer.Ordinal),
        JsonArray a => a.Select(ToValue).ToList(),
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.Number => v.GetValue<double>(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        },
        _ => null,
    };
}

/// <summary>The refs being inlined, to stop at a self-reference.</summary>
internal sealed class RefChain(string head, RefChain? tail)
{
    public bool Contains(string value) => head == value || tail?.Contains(value) == true;
}
