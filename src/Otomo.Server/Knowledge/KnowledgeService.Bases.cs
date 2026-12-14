using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Knowledge.Graph;
using Otomo.Providers;

namespace Otomo.Server.Knowledge;

/// <summary>What a knowledge base is created or updated with (spec 11 §5.2, §7 "Settings").</summary>
public sealed record KnowledgeBaseSettings(
    string Name,
    string? Description,
    ModelRef? EmbeddingModel,
    int? EmbeddingDimensions,
    ChunkingSettings? Chunking,
    GraphExtractionSettings? GraphExtraction);

/// <summary>An entity with its relations and the chunks that mention it (graph explorer side panel).</summary>
public sealed record EntityDetail(GraphNode Entity, IReadOnlyList<GraphEdge> Relations, IReadOnlyList<GraphNode> RelatedEntities,
    IReadOnlyList<(GraphNode Chunk, KnowledgeDocument? Document)> Chunks);

public sealed partial class KnowledgeService
{
    public const int MaxNameLength = 100;
    public const int MaxDescriptionLength = 500;
    public const int MaxEntityTypes = 30;
    public const int MaxEntityTypeLength = 50;
    public const int MaxGraphNodes = 500;

    public async Task<KnowledgeBase> CreateBaseAsync(KnowledgeBaseSettings settings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var (name, description) = ValidateText(settings);
        var model = settings.EmbeddingModel ?? (await db.Workspaces.AsNoTracking().FirstOrDefaultAsync(w => w.Id == db.CurrentWorkspaceId, ct))?.Settings.DefaultEmbeddingModel
            ?? throw OtomoException.Validation("embedding_model_required", "Choose an embedding model, or set a default embedding model for the workspace.");
        var kb = new KnowledgeBase
        {
            Name = name,
            Description = description,
            GraphId = Guid.CreateVersion7(),
            EmbeddingModel = model,
            EmbeddingDimensions = await DimensionsAsync(model, settings.EmbeddingDimensions, ct),
            Chunking = ValidateChunking(settings.Chunking ?? new ChunkingSettings()),
            GraphExtraction = ValidateGraph(settings.GraphExtraction ?? new GraphExtractionSettings()),
            Status = KnowledgeBaseStatus.Ready,
        };
        db.KnowledgeBases.Add(kb);
        await db.SaveChangesAsync(ct);
        return kb;
    }

    /// <summary>
    /// Changes the settings. A different embedding model does not touch the graph: it becomes the pending model, the base
    /// needs a reindex, and search and ingestion keep using the indexed model until the reindex swaps it in (§6.4).
    /// Chunking and graph settings apply to documents ingested from now on (and to reingested ones).
    /// </summary>
    public async Task<KnowledgeBase> UpdateBaseAsync(Guid id, KnowledgeBaseSettings settings, int ifMatch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var kb = await db.KnowledgeBases.FirstOrDefaultAsync(k => k.Id == id, ct)
            ?? throw OtomoException.NotFound("knowledge_base_not_found", "The knowledge base does not exist.");
        if (kb.ConcurrencyStamp != ifMatch)
        {
            throw new OtomoException("concurrency_conflict", "The resource was changed by someone else. Reload it and try again.", 412);
        }
        db.Entry(kb).Property(k => k.ConcurrencyStamp).OriginalValue = ifMatch;
        var (name, description) = ValidateText(settings);
        kb.Name = name;
        kb.Description = description;
        kb.Chunking = ValidateChunking(settings.Chunking ?? kb.Chunking);
        kb.GraphExtraction = ValidateGraph(settings.GraphExtraction ?? kb.GraphExtraction);
        if (settings.EmbeddingModel is { } model)
        {
            var target = kb.PendingEmbeddingModel ?? kb.EmbeddingModel;
            var targetDimensions = kb.PendingEmbeddingDimensions ?? kb.EmbeddingDimensions;
            var changed = model != target || (settings.EmbeddingDimensions is { } d && d != targetDimensions);
            if (changed && kb.ReindexTaskId is not null)
            {
                throw OtomoException.Conflict("reindex_running", "A reindex is running; change the embedding model when it has finished.");
            }
            if (model == kb.EmbeddingModel && (settings.EmbeddingDimensions ?? kb.EmbeddingDimensions) == kb.EmbeddingDimensions)
            {
                kb.PendingEmbeddingModel = null;
                kb.PendingEmbeddingDimensions = null;
                if (kb.Status == KnowledgeBaseStatus.NeedsReindex)
                {
                    kb.Status = KnowledgeBaseStatus.Ready;
                }
            }
            else if (changed)
            {
                kb.PendingEmbeddingDimensions = await DimensionsAsync(model, settings.EmbeddingDimensions, ct);
                kb.PendingEmbeddingModel = model;
                kb.Status = KnowledgeBaseStatus.NeedsReindex;
            }
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new OtomoException("concurrency_conflict", "The resource was changed by someone else. Reload it and try again.", 412);
        }
        return kb;
    }

    /// <summary>Deletes the base, its documents and its graphs; refused (409 <c>in_use</c>) while an agent's current version uses it.</summary>
    public async Task DeleteBaseAsync(Guid id, CancellationToken ct)
    {
        var kb = await db.KnowledgeBases.FirstOrDefaultAsync(k => k.Id == id, ct)
            ?? throw OtomoException.NotFound("knowledge_base_not_found", "The knowledge base does not exist.");
        await references.EnsureUnreferencedAsync(ReferencedKind.KnowledgeBase, id, ct);
        var tasks = await db.KnowledgeDocuments.AsNoTracking().Where(d => d.KnowledgeBaseId == id && d.IngestTaskId != null)
            .Select(d => d.IngestTaskId!.Value).ToListAsync(ct);
        foreach (var task in tasks)
        {
            await harness.CancelTaskAsync(task, "The knowledge base was deleted.", ct);
        }
        if (kb.ReindexTaskId is { } reindex)
        {
            await harness.CancelTaskAsync(reindex, "The knowledge base was deleted.", ct);
        }
        db.KnowledgeBases.Remove(kb); // documents cascade
        await db.SaveChangesAsync(ct);
        foreach (var graphId in new[] { kb.GraphId, kb.PendingGraphId }.OfType<Guid>())
        {
            using (await locks.AcquireAsync(graphId, ct))
            {
                await graph.DeleteGraphAsync(db.Workspace.WorkspaceId, graphId, ct);
            }
        }
    }

    /// <summary>Removes a document: its ingestion is cancelled, its nodes leave the graph (and entities only it mentioned).</summary>
    public async Task DeleteDocumentAsync(Guid knowledgeBaseId, Guid documentId, CancellationToken ct)
    {
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var document = await db.KnowledgeDocuments.FirstOrDefaultAsync(d => d.Id == documentId && d.KnowledgeBaseId == kb.Id, ct)
            ?? throw OtomoException.NotFound("document_not_found", "The document does not exist.");
        await CancelIngestAsync(document, "The document was deleted.", ct);
        db.KnowledgeDocuments.Remove(document);
        await db.SaveChangesAsync(ct);
        foreach (var graphId in new[] { kb.GraphId, kb.PendingGraphId }.OfType<Guid>())
        {
            using (await locks.AcquireAsync(graphId, ct))
            {
                await graph.DeleteDocumentAsync(db.Workspace.WorkspaceId, graphId, document.Id, ct);
            }
        }
        await KnowledgeProjections.UpdateCountersAsync(db, kb.Id, null, ct);
    }

    public async Task<KnowledgeDocument> GetDocumentAsync(Guid knowledgeBaseId, Guid documentId, CancellationToken ct) =>
        await db.KnowledgeDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId && d.KnowledgeBaseId == knowledgeBaseId, ct)
        ?? throw OtomoException.NotFound("document_not_found", "The document does not exist.");

    /// <summary>The document's chunks (IDs and data) in order, for inspection.</summary>
    public async Task<IReadOnlyList<(Guid Id, ChunkNodeData Data)>> GetChunkNodesAsync(Guid knowledgeBaseId, Guid documentId, CancellationToken ct)
    {
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var document = await GetDocumentAsync(kb.Id, documentId, ct);
        var chunks = new List<(Guid Id, ChunkNodeData Data)>();
        await foreach (var node in graph.ListNodesAsync(db.Workspace.WorkspaceId, kb.GraphId, KnowledgeLabels.Chunk, document.Id, ct))
        {
            if (node.Data.Deserialize<ChunkNodeData>(OtomoJson.Options) is { } data)
            {
                chunks.Add((node.Id, data));
            }
        }
        return [.. chunks.OrderBy(c => c.Data.Index)];
    }

    /// <summary>
    /// Entities and relations for the graph explorer: without <paramref name="entity"/> the most mentioned entities and the
    /// relations between them; with it, the entities whose name contains it and their relations up to <paramref name="depth"/> hops.
    /// </summary>
    public async Task<(IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges, bool Truncated)> GetGraphAsync(
        Guid knowledgeBaseId, string? entity, int depth, int limit, CancellationToken ct)
    {
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var workspace = db.Workspace.WorkspaceId;
        limit = Math.Clamp(limit, 1, MaxGraphNodes);
        depth = Math.Clamp(depth, 0, 3);
        var nodes = new Dictionary<Guid, GraphNode>();
        var edges = new Dictionary<Guid, GraphEdge>();
        var truncated = false;
        if (string.IsNullOrWhiteSpace(entity))
        {
            foreach (var node in await graph.TopEntitiesAsync(workspace, kb.GraphId, limit + 1, ct))
            {
                if (nodes.Count == limit)
                {
                    truncated = true;
                    break;
                }
                nodes[node.Id] = node;
            }
            foreach (var edge in await graph.GetRelationsAsync(workspace, kb.GraphId, nodes.Keys, ct))
            {
                if (nodes.ContainsKey(edge.From) && nodes.ContainsKey(edge.To))
                {
                    edges[edge.Id] = edge;
                }
            }
            return ([.. nodes.Values], [.. edges.Values], truncated);
        }

        var query = GraphExtraction.Normalize(entity);
        await foreach (var node in graph.ListNodesAsync(workspace, kb.GraphId, KnowledgeLabels.Entity, null, ct))
        {
            if (node.Data.TryGetProperty("normalizedName", out var n) && n.GetString() is { } name && name.Contains(query, StringComparison.Ordinal))
            {
                nodes[node.Id] = node;
                if (nodes.Count >= Math.Min(limit, 20))
                {
                    break;
                }
            }
        }
        var frontier = nodes.Keys.ToList();
        for (var hop = 0; hop < depth && frontier.Count > 0 && !truncated; hop++)
        {
            var relations = await graph.GetRelationsAsync(workspace, kb.GraphId, frontier, ct);
            var next = new List<Guid>();
            foreach (var edge in relations)
            {
                edges[edge.Id] = edge;
                foreach (var id in new[] { edge.From, edge.To })
                {
                    if (!nodes.ContainsKey(id) && !next.Contains(id))
                    {
                        if (nodes.Count + next.Count >= limit)
                        {
                            truncated = true;
                            continue;
                        }
                        next.Add(id);
                    }
                }
            }
            foreach (var node in await graph.GetNodesAsync(workspace, kb.GraphId, next, ct))
            {
                nodes[node.Id] = node;
            }
            frontier = next;
        }
        return ([.. nodes.Values], [.. edges.Values.Where(e => nodes.ContainsKey(e.From) && nodes.ContainsKey(e.To))], truncated);
    }

    /// <summary>One entity, its relations and up to 20 chunks that mention it, with their documents.</summary>
    public async Task<EntityDetail> GetEntityAsync(Guid knowledgeBaseId, Guid entityId, CancellationToken ct)
    {
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var workspace = db.Workspace.WorkspaceId;
        var entity = (await graph.GetNodesAsync(workspace, kb.GraphId, [entityId], ct)).FirstOrDefault(n => n.Label == KnowledgeLabels.Entity)
            ?? throw OtomoException.NotFound("entity_not_found", "The entity does not exist.");
        var relations = await graph.GetRelationsAsync(workspace, kb.GraphId, [entityId], ct);
        var related = await graph.GetNodesAsync(workspace, kb.GraphId, [.. relations.Select(r => r.From == entityId ? r.To : r.From).Distinct()], ct);
        var chunkIds = (await graph.GetMentioningChunksAsync(workspace, kb.GraphId, [entityId], 20, ct)).GetValueOrDefault(entityId) ?? [];
        var chunks = await graph.GetNodesAsync(workspace, kb.GraphId, chunkIds, ct);
        var documentIds = chunks.Select(c => c.Data.TryGetProperty("documentId", out var d) && d.TryGetGuid(out var g) ? g : Guid.Empty).Distinct().ToList();
        var documents = await db.KnowledgeDocuments.AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        return new EntityDetail(entity, relations, related,
            [.. chunks.Select(c => (c, c.Data.TryGetProperty("documentId", out var d) && d.TryGetGuid(out var g) ? documents.GetValueOrDefault(g) : null))]);
    }

    private static (string Name, string Description) ValidateText(KnowledgeBaseSettings settings)
    {
        var name = settings.Name?.Trim() ?? "";
        if (name.Length == 0 || name.Length > MaxNameLength)
        {
            throw OtomoException.Validation("invalid_name", $"The name must have 1 to {MaxNameLength} characters.");
        }
        var description = settings.Description?.Trim() ?? "";
        if (description.Length > MaxDescriptionLength)
        {
            throw OtomoException.Validation("invalid_description", $"The description can have at most {MaxDescriptionLength} characters.");
        }
        return (name, description);
    }

    private static ChunkingSettings ValidateChunking(ChunkingSettings chunking)
    {
        if (chunking.TargetTokens is < 100 or > 4000)
        {
            throw OtomoException.Validation("invalid_chunking", "Chunks must target 100 to 4,000 tokens.");
        }
        if (chunking.OverlapTokens < 0 || chunking.OverlapTokens > chunking.TargetTokens / 2)
        {
            throw OtomoException.Validation("invalid_chunking", "The overlap must be between 0 and half the target size.");
        }
        return chunking;
    }

    private static GraphExtractionSettings ValidateGraph(GraphExtractionSettings settings)
    {
        var types = (settings.EntityTypes ?? []).Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (settings.Enabled && types.Length == 0)
        {
            throw OtomoException.Validation("invalid_entity_types", "Graph extraction needs at least one entity type.");
        }
        if (types.Length > MaxEntityTypes || types.Any(t => t.Length > MaxEntityTypeLength))
        {
            throw OtomoException.Validation("invalid_entity_types", $"Use at most {MaxEntityTypes} entity types of at most {MaxEntityTypeLength} characters.");
        }
        return settings with { EntityTypes = types.Length == 0 ? new GraphExtractionSettings().EntityTypes : types };
    }

    /// <summary>The given dimensions, the catalog's, or what the model answers for a probe.</summary>
    private async Task<int> DimensionsAsync(ModelRef model, int? requested, CancellationToken ct)
    {
        var info = await catalog.GetAsync(model, ct)
            ?? throw OtomoException.Validation("model_not_found", $"The model {model.ModelId} is not offered by an enabled connection.");
        if (!info.IsEmbedding)
        {
            throw OtomoException.Validation("not_an_embedding_model", $"{info.DisplayName} is not an embedding model.");
        }
        if (requested is { } dimensions)
        {
            return dimensions is >= 8 and <= 8192 ? dimensions
                : throw OtomoException.Validation("invalid_dimensions", "Embedding dimensions must be between 8 and 8,192.");
        }
        if (info.EmbeddingDimensions is { } known)
        {
            return known;
        }
        var generator = await models.GetEmbeddingGeneratorAsync(model, new ModelCallContext(ModelPurpose.Embedding), ct);
        var probe = await generator.GenerateAsync(["dimension probe"], cancellationToken: ct);
        return probe.Count == 1 && probe[0].Vector.Length > 0 ? probe[0].Vector.Length
            : throw new OtomoException("embedding_failed", "The embedding model returned no vector.", 502);
    }
}
