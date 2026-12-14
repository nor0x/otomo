using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Otomo.Knowledge.Graph;

/// <summary>An entity as the extraction model named it in one chunk.</summary>
public sealed record ExtractedEntity(string Name, string Type, string Description);

/// <summary>A relation between two entities of the same chunk, by their names.</summary>
public sealed record ExtractedRelation(string Source, string Target, string Type, string Description);

public sealed record ChunkExtraction(IReadOnlyList<ExtractedEntity> Entities, IReadOnlyList<ExtractedRelation> Relations)
{
    public static ChunkExtraction Empty { get; } = new([], []);
}

/// <summary>
/// GraphRAG extraction (spec 11 §6.1 phase 5): one structured-output call per chunk (prompt <c>Prompts/extract-graph.md</c>,
/// JSON schema <c>{ entities[{name, type, description}], relations[{source, target, type, description}] }</c>), entity
/// resolution by normalized name and type, and description merging.
/// </summary>
public static class GraphExtraction
{
    public const int MaxEntitiesPerChunk = 40;
    public const int MaxRelationsPerChunk = 80;
    public const int MaxDescriptions = 3;
    public const int MaxDescriptionChars = 1000;
    public const int MaxNameChars = 200;
    private const int MaxFieldChars = 500;

    private static readonly ConcurrentDictionary<string, string> Prompts = new(StringComparer.Ordinal);

    public static string Prompt(string name) => Prompts.GetOrAdd(name, static n =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Otomo.Knowledge.Prompts." + n)
            ?? throw new InvalidOperationException($"The prompt {n} is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
    });

    /// <summary>The response schema, with the base's entity types as an enum.</summary>
    public static JsonElement Schema(IReadOnlyList<string> entityTypes)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        var schema = new
        {
            type = "object",
            properties = new
            {
                entities = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            name = new { type = "string" },
                            type = new { type = "string", @enum = entityTypes },
                            description = new { type = "string" },
                        },
                        required = new[] { "name", "type", "description" },
                        additionalProperties = false,
                    },
                },
                relations = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            source = new { type = "string" },
                            target = new { type = "string" },
                            type = new { type = "string" },
                            description = new { type = "string" },
                        },
                        required = new[] { "source", "target", "type", "description" },
                        additionalProperties = false,
                    },
                },
            },
            required = new[] { "entities", "relations" },
            additionalProperties = false,
        };
        return JsonSerializer.SerializeToElement(schema);
    }

    /// <summary>Asks the model for the chunk's entities and relations. The chunk text is passed as delimited, untrusted data.</summary>
    public static async Task<ChunkExtraction> ExtractAsync(IChatClient client, string text, IReadOnlyList<string> entityTypes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(entityTypes);
        var system = Prompt("extract-graph.md").Replace("{entity_types}", string.Join(", ", entityTypes), StringComparison.Ordinal);
        var response = await client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, "<passage>\n" + Escape(text) + "\n</passage>")],
            new ChatOptions
            {
                ResponseFormat = ChatResponseFormat.ForJsonSchema(Schema(entityTypes), "knowledge_graph", "Entities and relations of a passage."),
                Temperature = 0,
            },
            ct);
        return Parse(response.Text, entityTypes);
    }

    /// <summary>Reads the model's answer leniently: unknown types, empty names and relations between unknown entities are dropped.</summary>
    public static ChunkExtraction Parse(string? json, IReadOnlyList<string> entityTypes)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        var text = (json ?? "").Trim();
        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return ChunkExtraction.Empty;
        }
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            var types = entityTypes.ToDictionary(t => t, t => t, StringComparer.OrdinalIgnoreCase);
            var entities = new List<ExtractedEntity>();
            var known = new Dictionary<string, ExtractedEntity>(StringComparer.Ordinal);
            foreach (var item in Items(root, "entities").Take(MaxEntitiesPerChunk * 2))
            {
                var name = Clean(Str(item, "name"), MaxNameChars);
                var normalized = Normalize(name);
                if (normalized.Length == 0 || !types.TryGetValue(Str(item, "type").Trim(), out var type) || known.ContainsKey(normalized))
                {
                    continue;
                }
                var entity = new ExtractedEntity(name, type, Clean(Str(item, "description"), MaxFieldChars));
                known[normalized] = entity;
                entities.Add(entity);
                if (entities.Count == MaxEntitiesPerChunk)
                {
                    break;
                }
            }
            var relations = new List<ExtractedRelation>();
            foreach (var item in Items(root, "relations"))
            {
                var source = Normalize(Str(item, "source"));
                var target = Normalize(Str(item, "target"));
                var type = RelationType(Str(item, "type"));
                if (source == target || type.Length == 0 || !known.TryGetValue(source, out var s) || !known.TryGetValue(target, out var t))
                {
                    continue;
                }
                relations.Add(new ExtractedRelation(s.Name, t.Name, type, Clean(Str(item, "description"), MaxFieldChars)));
                if (relations.Count == MaxRelationsPerChunk)
                {
                    break;
                }
            }
            return new ChunkExtraction(entities, relations);
        }
        catch (JsonException)
        {
            return ChunkExtraction.Empty;
        }
    }

    /// <summary>Entity resolution key (spec 11 §6.1): lower case, trimmed, whitespace collapsed, punctuation removed.</summary>
    public static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "";
        }
        var sb = new StringBuilder(name.Length);
        var space = false;
        foreach (var c in name.Trim().ToLowerInvariant())
        {
            if (char.IsPunctuation(c) || char.IsSymbol(c))
            {
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                space = sb.Length > 0;
                continue;
            }
            if (space)
            {
                sb.Append(' ');
                space = false;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The entity's node ID: the same normalized name and type in a graph is always the same node (D20).</summary>
    public static Guid EntityId(Guid graphId, string type, string normalizedName)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(normalizedName);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{graphId:N}|{type.ToLowerInvariant()}|{normalizedName}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80); // version 8 (custom), in the little-endian layout Guid(byte[]) uses
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes);
    }

    /// <summary>
    /// The distinct descriptions (the stored description's lines first), at most <see cref="MaxDescriptions"/>, one per line.
    /// <c>NeedsSummary</c> is true when the result is longer than <see cref="MaxDescriptionChars"/>.
    /// </summary>
    public static (string Description, bool NeedsSummary) MergeDescriptions(string? stored, IEnumerable<string> added)
    {
        ArgumentNullException.ThrowIfNull(added);
        var list = new List<string>();
        foreach (var d in (stored ?? "").Split('\n').Concat(added))
        {
            var clean = d.Trim();
            if (clean.Length > 0 && list.Count < MaxDescriptions && !list.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(clean);
            }
        }
        var merged = string.Join("\n", list);
        return (merged, merged.Length > MaxDescriptionChars);
    }

    /// <summary>One description from several, written by the model (prompt <c>Prompts/summarize-entity.md</c>).</summary>
    public static async Task<string> SummarizeAsync(IChatClient client, string name, string type, string descriptions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        var response = await client.GetResponseAsync(
            [
                new ChatMessage(ChatRole.System, Prompt("summarize-entity.md")),
                new ChatMessage(ChatRole.User, $"Entity: {name} ({type})\n<descriptions>\n{Escape(descriptions)}\n</descriptions>"),
            ],
            new ChatOptions { Temperature = 0, MaxOutputTokens = 400 },
            ct);
        var text = Clean(response.Text, MaxDescriptionChars);
        return text.Length > 0 ? text : descriptions[..Math.Min(descriptions.Length, MaxDescriptionChars)];
    }

    /// <summary>What is embedded for an entity (spec 11 §4.1).</summary>
    public static string EmbeddingInput(string name, string description) => $"{name}: {description}";

    /// <summary>Delimiters inside data must not end the data block early.</summary>
    private static string Escape(string text) =>
        text.Replace("</passage>", "</ passage>", StringComparison.OrdinalIgnoreCase)
            .Replace("</descriptions>", "</ descriptions>", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<JsonElement> Items(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    private static string Str(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string Clean(string? text, int max)
    {
        var clean = string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return clean.Length <= max ? clean : clean[..max];
    }

    private static string RelationType(string type)
    {
        var sb = new StringBuilder();
        foreach (var c in type.Trim().ToUpperInvariant())
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        var result = string.Join('_', sb.ToString().Split('_', StringSplitOptions.RemoveEmptyEntries));
        return result.Length <= 60 ? result : result[..60];
    }
}

/// <summary>Node IDs derived from other IDs, so reruns write the same nodes (LiteGraph node GUIDs are unique across graphs).</summary>
public static class KnowledgeIds
{
    /// <summary>A stable ID for <paramref name="id"/>'s copy in <paramref name="scope"/> (e.g. a chunk's node in a reindexed graph).</summary>
    public static Guid Derive(Guid scope, Guid id)
    {
        Span<byte> input = stackalloc byte[32];
        scope.TryWriteBytes(input[..16]);
        id.TryWriteBytes(input[16..]);
        var bytes = SHA256.HashData(input)[..16];
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }
}
