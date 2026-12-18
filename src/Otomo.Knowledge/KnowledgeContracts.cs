using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Knowledge;

/// <summary>How <see cref="IKnowledgeService.SearchAsync"/> finds chunks (spec 11 §6.2).</summary>
public enum RetrievalMode { Auto, Vector, Keyword, Graph }

/// <summary>A search over one or more knowledge bases.</summary>
public sealed record KnowledgeQuery(string Text, IReadOnlyList<Guid> KnowledgeBaseIds, int TopK = 8, RetrievalMode Mode = RetrievalMode.Auto);

/// <summary>A chunk that matched a query.</summary>
public sealed record KnowledgeHit(
    Guid KnowledgeBaseId,
    string KnowledgeBaseName,
    Guid DocumentId,
    string DocumentTitle,
    Guid ChunkId,
    string Text,
    double Score,
    int? Page,
    string[] Headings);

/// <summary>A relation of an entity, as search results and the explorer show it.</summary>
public sealed record EntityRelationSummary(string Type, string Target, string? Description);

/// <summary>An entity related to a query (graph retrieval).</summary>
public sealed record EntitySummary(
    Guid KnowledgeBaseId,
    Guid EntityId,
    string Name,
    string Type,
    string Description,
    IReadOnlyList<EntityRelationSummary> Relations);

public sealed record KnowledgeSearchResult(IReadOnlyList<KnowledgeHit> Hits, IReadOnlyList<EntitySummary> Entities)
{
    public static KnowledgeSearchResult Empty { get; } = new([], []);
}

/// <summary>
/// The knowledge area as the runtime uses it (spec 11 §5): adding documents starts their ingestion task; search runs the
/// retrieval of §6.2. Implemented by the server (it needs the database and the durable harness).
/// </summary>
public interface IKnowledgeService
{
    /// <summary>Adds an uploaded file. A file with the same content as a document of the base returns that document.</summary>
    Task<KnowledgeDocument> AddFileAsync(Guid knowledgeBaseId, Guid fileId, string? title, CancellationToken ct);

    /// <summary>Adds a web page or file by URL; it is fetched by the ingestion task through the SSRF-guarded fetcher.</summary>
    Task<KnowledgeDocument> AddUrlAsync(Guid knowledgeBaseId, string url, CancellationToken ct);

    Task<KnowledgeDocument> AddTextAsync(Guid knowledgeBaseId, string title, string markdown, KnowledgeSourceKind kind, CancellationToken ct);

    Task<KnowledgeSearchResult> SearchAsync(KnowledgeQuery query, CancellationToken ct);

    /// <summary>Re-embeds the base's chunks with its current embedding model into a new graph (spec 11 §6.4).</summary>
    Task ReindexAsync(Guid knowledgeBaseId, CancellationToken ct);
}

/// <summary>A chunk as the ingestion task stores it between phases (the chunk list blob).</summary>
public sealed record StoredChunk(Guid Id, int Index, string Text, string[] Headings, int? Page, int CharStart, int CharEnd, int TokenCount)
{
    /// <summary>What is embedded for a chunk: its heading path, then its text (spec 11 §4.1).</summary>
    public string EmbeddingInput => KnowledgeText.EmbeddingInput(Headings, Text);
}

public static class KnowledgeText
{
    /// <summary>The heading path (unless the text already starts with its last heading) and the text.</summary>
    public static string EmbeddingInput(IReadOnlyList<string> headings, string text)
    {
        ArgumentNullException.ThrowIfNull(headings);
        ArgumentNullException.ThrowIfNull(text);
        if (headings.Count == 0)
        {
            return text;
        }
        return string.Join(" > ", headings) + "\n\n" + text;
    }

    /// <summary>Content hash of a document added by URL: the URL stands in for the content until it is fetched.</summary>
    public static string UrlHash(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        return Sha256Hex("url\n" + url.AbsoluteUri);
    }

    public static string Sha256Hex(string text) => Sha256Hex(System.Text.Encoding.UTF8.GetBytes(text));

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    /// <summary>Embeddings in a memo: float32 little-endian, base64 (compact and exact).</summary>
    public static string PackVectors(IReadOnlyList<float[]> vectors)
    {
        ArgumentNullException.ThrowIfNull(vectors);
        var dims = vectors.Count == 0 ? 0 : vectors[0].Length;
        var bytes = new byte[4 + (vectors.Count * dims * 4)];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), dims);
        var offset = 4;
        foreach (var vector in vectors)
        {
            if (vector.Length != dims)
            {
                throw new OtomoException("embedding_dimensions_mismatch", "The embedding model returned vectors of different lengths.");
            }
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(vector.AsSpan()).CopyTo(bytes.AsSpan(offset));
            offset += dims * 4;
        }
        return Convert.ToBase64String(bytes);
    }

    public static float[][] UnpackVectors(string packed)
    {
        ArgumentNullException.ThrowIfNull(packed);
        var bytes = Convert.FromBase64String(packed);
        var dims = BitConverter.ToInt32(bytes, 0);
        if (dims == 0)
        {
            return [];
        }
        var count = (bytes.Length - 4) / (dims * 4);
        var result = new float[count][];
        for (var i = 0; i < count; i++)
        {
            result[i] = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(bytes.AsSpan(4 + (i * dims * 4), dims * 4)).ToArray();
        }
        return result;
    }
}
