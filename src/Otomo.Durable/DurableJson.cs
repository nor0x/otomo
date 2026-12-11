using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Otomo.Durable;

/// <summary>JSON settings for task state, state docs, signals, memos and events: web defaults, enums as strings.</summary>
public static class DurableJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    internal static JsonNode? ToNode<T>(T value, JsonSerializerOptions options) => JsonSerializer.SerializeToNode(value, options);

    internal static JsonNode ToRequiredNode<T>(T value, JsonSerializerOptions options) =>
        JsonSerializer.SerializeToNode(value, options) ?? throw new ArgumentException("The value serializes to JSON null.", nameof(value));

    internal static T FromNode<T>(JsonNode? node, JsonSerializerOptions options) =>
        node is null ? default! : node.Deserialize<T>(options)!;

    public static string Serialize(JsonNode? node) => node?.ToJsonString() ?? "null";

    public static JsonNode? Parse(string? json) => json is null ? null : JsonNode.Parse(json);
}
