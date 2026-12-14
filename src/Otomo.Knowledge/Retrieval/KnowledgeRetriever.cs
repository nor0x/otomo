using System.Text.Json;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Knowledge.Graph;
using Otomo.Providers;

namespace Otomo.Knowledge.Retrieval;

/// <summary>Document titles for hits; documents missing from the answer (deleted meanwhile) drop their hits.</summary>
public delegate Task<IReadOnlyDictionary<Guid, string>> DocumentTitleLookup(IReadOnlyCollection<Guid> documentIds, CancellationToken ct);

/// <summary>
/// Hybrid retrieval over knowledge bases (spec 11 §6.2): vector and keyword search on chunks fused with Reciprocal Rank
/// Fusion, a boost for chunks that mention entities close to the query, entity summaries, and removal of overlapping
/// neighbor chunks. <c>Vector</c>, <c>Keyword</c> and <c>Graph</c> modes run only their step.
/// </summary>
public sealed class KnowledgeRetriever(IKnowledgeGraphStore graph, IModelClientFactory models, ILogger<KnowledgeRetriever> log)
{
    /// <summary>The RRF constant (spec 11 §6.2 step 3).</summary>
    public const int RrfK = 60;

    /// <summary>Candidates per list, as a multiple of topK (step 2).</summary>
    public const int CandidateFactor = 3;

    /// <summary>Entities found per base by vector search (step 4).</summary>
    public const int EntityCount = 5;

    /// <summary>
    /// The graph boost in "RRF-equivalent" units: fused scores are reported normalized, so that a chunk ranked first in both
    /// lists scores 1, and a chunk mentioning a found entity gets +0.2 on that scale.
    /// </summary>
    public const double GraphBoost = 0.2;

    public const int MaxTopK = 50;
    private const int RelationsPerEntity = 5;
    private const int ChunksPerEntity = 50;

    private static readonly double MaxRrf = 2.0 / (RrfK + 1);

    public async Task<KnowledgeSearchResult> SearchAsync(
        Guid workspaceId, IReadOnlyList<KnowledgeBase> bases, string query, int topK, RetrievalMode mode, DocumentTitleLookup titles, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bases);
        ArgumentNullException.ThrowIfNull(titles);
        query = (query ?? "").Trim();
        if (query.Length == 0 || bases.Count == 0)
        {
            return KnowledgeSearchResult.Empty;
        }
        topK = Math.Clamp(topK, 1, MaxTopK);
        var vectors = new Dictionary<(Guid, string, int), float[]?>();
        var candidates = new List<Candidate>();
        var entities = new List<EntitySummary>();
        foreach (var kb in bases.DistinctBy(b => b.Id))
        {
            var (found, summaries) = await SearchBaseAsync(workspaceId, kb, query, topK, mode, vectors, ct);
            candidates.AddRange(found);
            entities.AddRange(summaries);
        }

        var ordered = candidates.OrderByDescending(c => c.Score).ThenBy(c => c.Data.Index).ToList();
        var names = await titles([.. ordered.Select(c => c.Data.DocumentId).Distinct()], ct);
        var kept = new List<Candidate>();
        foreach (var candidate in ordered)
        {
            if (kept.Count == topK)
            {
                break;
            }
            if (!names.ContainsKey(candidate.Data.DocumentId) || kept.Any(k => Overlaps(k, candidate)))
            {
                continue;
            }
            kept.Add(candidate);
        }
        var hits = kept.Select(c => new KnowledgeHit(
            c.Base.Id, c.Base.Name, c.Data.DocumentId, names[c.Data.DocumentId], c.ChunkId, c.Data.Text, Math.Round(c.Score, 6), c.Data.Page, c.Data.Headings)).ToList();
        return new KnowledgeSearchResult(hits, entities);
    }

    private async Task<(List<Candidate> Candidates, List<EntitySummary> Entities)> SearchBaseAsync(
        Guid workspaceId, KnowledgeBase kb, string query, int topK, RetrievalMode mode, Dictionary<(Guid, string, int), float[]?> vectors, CancellationToken ct)
    {
        var n = topK * CandidateFactor;
        var graphEnabled = kb.GraphExtraction.Enabled;
        var needVector = mode is RetrievalMode.Auto or RetrievalMode.Vector || (graphEnabled && mode == RetrievalMode.Graph);
        var vector = needVector ? await QueryVectorAsync(kb, query, vectors, ct) : null;

        IReadOnlyList<ScoredNode> byVector = vector is not null && mode is RetrievalMode.Auto or RetrievalMode.Vector
            ? await graph.VectorSearchAsync(workspaceId, kb.GraphId, KnowledgeLabels.Chunk, vector!, n, ct)
            : [];
        IReadOnlyList<ScoredNode> byKeyword = mode is RetrievalMode.Auto or RetrievalMode.Keyword
            ? await graph.KeywordSearchAsync(workspaceId, kb.GraphId, KnowledgeLabels.Chunk, query, n, ct)
            : [];
        IReadOnlyList<ScoredNode> foundEntities = vector is not null && graphEnabled && mode is RetrievalMode.Auto or RetrievalMode.Graph
            ? [.. (await graph.VectorSearchAsync(workspaceId, kb.GraphId, KnowledgeLabels.Entity, vector!, EntityCount, ct)).Where(e => e.Score > 0)]
            : [];

        var candidates = new Dictionary<Guid, Candidate>();
        switch (mode)
        {
            case RetrievalMode.Vector:
                Add(candidates, kb, byVector, (_, node) => node.Score);
                break;
            case RetrievalMode.Keyword:
                Add(candidates, kb, byKeyword, (_, node) => node.Score);
                break;
            case RetrievalMode.Auto:
                Add(candidates, kb, byVector, (rank, _) => Rrf(rank));
                Add(candidates, kb, byKeyword, (rank, _) => Rrf(rank));
                foreach (var c in candidates.Values)
                {
                    c.Score /= MaxRrf;
                }
                break;
        }

        if (foundEntities.Count > 0)
        {
            var mentions = await graph.GetMentioningChunksAsync(workspaceId, kb.GraphId, [.. foundEntities.Select(e => e.NodeId)], ChunksPerEntity, ct);
            if (mode == RetrievalMode.Auto)
            {
                var mentioned = mentions.Values.SelectMany(c => c).ToHashSet();
                foreach (var c in candidates.Values.Where(c => mentioned.Contains(c.ChunkId)))
                {
                    c.Score += GraphBoost;
                }
            }
            else
            {
                // Graph mode: the chunks mentioning the found entities, scored by the similarity of the entities they mention.
                var scores = new Dictionary<Guid, double>();
                foreach (var entity in foundEntities)
                {
                    foreach (var chunk in mentions.GetValueOrDefault(entity.NodeId) ?? [])
                    {
                        scores[chunk] = scores.GetValueOrDefault(chunk) + entity.Score;
                    }
                }
                var nodes = await graph.GetNodesAsync(workspaceId, kb.GraphId, [.. scores.Keys], ct);
                foreach (var node in nodes.Where(x => x.Label == KnowledgeLabels.Chunk))
                {
                    if (ChunkData(node.Data) is { } data)
                    {
                        candidates[node.Id] = new Candidate(kb, node.Id, data) { Score = scores[node.Id] };
                    }
                }
            }
        }
        var summaries = foundEntities.Count > 0 ? await SummariesAsync(workspaceId, kb, foundEntities, ct) : [];
        return ([.. candidates.Values], summaries);
    }

    private async Task<List<EntitySummary>> SummariesAsync(Guid workspaceId, KnowledgeBase kb, IReadOnlyList<ScoredNode> found, CancellationToken ct)
    {
        var ids = found.Select(e => e.NodeId).ToList();
        var relations = await graph.GetRelationsAsync(workspaceId, kb.GraphId, ids, ct);
        var others = relations.SelectMany(r => new[] { r.From, r.To }).Except(ids).Distinct().ToList();
        var names = (await graph.GetNodesAsync(workspaceId, kb.GraphId, others, ct)).ToDictionary(n => n.Id, n => n.Name);
        foreach (var e in found)
        {
            if (EntityData(e.Data) is { } d)
            {
                names[e.NodeId] = d.Name;
            }
        }
        var result = new List<EntitySummary>();
        foreach (var e in found)
        {
            if (EntityData(e.Data) is not { } data)
            {
                continue;
            }
            var top = relations
                .Where(r => r.From == e.NodeId || r.To == e.NodeId)
                .Select(r => (Edge: r, Weight: r.Data.TryGetProperty("weight", out var w) && w.TryGetDouble(out var x) ? x : 1))
                .OrderByDescending(r => r.Weight)
                .Take(RelationsPerEntity)
                .Select(r =>
                {
                    var outgoing = r.Edge.From == e.NodeId;
                    var type = r.Edge.Data.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                    var description = r.Edge.Data.TryGetProperty("description", out var dd) ? dd.GetString() : null;
                    var other = names.GetValueOrDefault(outgoing ? r.Edge.To : r.Edge.From, "");
                    // Incoming relations read from the other entity: "<- PART_OF Harbor Society".
                    return new EntityRelationSummary(outgoing ? type : "<- " + type, other, string.IsNullOrWhiteSpace(description) ? null : description);
                })
                .ToList();
            result.Add(new EntitySummary(kb.Id, e.NodeId, data.Name, data.Type, data.Description, top));
        }
        return result;
    }

    /// <summary>The query's embedding with the base's model, shared by bases with the same model; null when it cannot be used.</summary>
    private async Task<float[]?> QueryVectorAsync(KnowledgeBase kb, string query, Dictionary<(Guid, string, int), float[]?> cache, CancellationToken ct)
    {
        var key = (kb.EmbeddingModel.ConnectionId, kb.EmbeddingModel.ModelId, kb.EmbeddingDimensions);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var generator = await models.GetEmbeddingGeneratorAsync(kb.EmbeddingModel, new ModelCallContext(ModelPurpose.Embedding), ct);
        var result = await generator.GenerateAsync([query], cancellationToken: ct);
        var vector = result.Count == 1 ? result[0].Vector.ToArray() : null;
        if (vector is not null && vector.Length != kb.EmbeddingDimensions)
        {
            // The model changed under the base; its stored vectors cannot be compared until it is reindexed.
            log.LogWarning("Query embedding of knowledge base {KnowledgeBaseId} has {Dimensions} dimensions, the base {Expected}; vector search skipped",
                kb.Id, vector.Length, kb.EmbeddingDimensions);
            vector = null;
        }
        cache[key] = vector;
        return vector;
    }

    private static void Add(Dictionary<Guid, Candidate> candidates, KnowledgeBase kb, IReadOnlyList<ScoredNode> nodes, Func<int, ScoredNode, double> score)
    {
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (!candidates.TryGetValue(node.NodeId, out var candidate))
            {
                if (ChunkData(node.Data) is not { } data)
                {
                    continue;
                }
                candidates[node.NodeId] = candidate = new Candidate(kb, node.NodeId, data);
            }
            candidate.Score += score(i + 1, node);
        }
    }

    private static double Rrf(int rank) => 1.0 / (RrfK + rank);

    /// <summary>Neighbor chunks of one document whose text overlaps (chunk overlap) count once: the better one is kept.</summary>
    private static bool Overlaps(Candidate kept, Candidate other) =>
        kept.Data.DocumentId == other.Data.DocumentId
        && Math.Abs(kept.Data.Index - other.Data.Index) == 1
        && kept.Data.CharStart < other.Data.CharEnd
        && other.Data.CharStart < kept.Data.CharEnd;

    private static ChunkNodeData? ChunkData(JsonElement data)
    {
        try
        {
            return data.ValueKind == JsonValueKind.Object ? data.Deserialize<ChunkNodeData>(OtomoJson.Options) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static EntityNodeData? EntityData(JsonElement data)
    {
        try
        {
            return data.ValueKind == JsonValueKind.Object ? data.Deserialize<EntityNodeData>(OtomoJson.Options) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class Candidate(KnowledgeBase kb, Guid chunkId, ChunkNodeData data)
    {
        public KnowledgeBase Base { get; } = kb;
        public Guid ChunkId { get; } = chunkId;
        public ChunkNodeData Data { get; } = data;
        public double Score { get; set; }
    }
}
