using System.Text.Json;

namespace Otomo.Knowledge.Graph;

// The knowledge graph store (spec 11 §5): a thin wrapper over LiteGraph, so nothing else in otomo depends on LiteGraph
// types. Tenant = workspace, graph = knowledge base (§4.1). Every method is scoped to one workspace's graph; another
// workspace's graph is never visible.

public interface IKnowledgeGraphStore
{
    /// <summary>Creates the workspace's tenant and the graph with a vector index of <paramref name="dimensions"/>; idempotent.</summary>
    Task EnsureGraphAsync(Guid workspaceId, Guid graphId, int dimensions, CancellationToken ct);

    /// <summary>Deletes the graph with all its nodes, edges and vectors, and its index file; a missing graph is ignored.</summary>
    Task DeleteGraphAsync(Guid workspaceId, Guid graphId, CancellationToken ct);

    /// <summary>
    /// Replaces a document's nodes: deletes the nodes tagged with its ID and its relation edges, then inserts the new
    /// document and chunk nodes with their edges, in one transaction. Entities stay; see <see cref="PruneEntitiesAsync"/>.
    /// </summary>
    Task ReplaceDocumentAsync(Guid workspaceId, Guid graphId, DocumentGraph doc, CancellationToken ct);

    /// <summary>Deletes a document's nodes and relation edges, then entities that nothing mentions any more.</summary>
    Task DeleteDocumentAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct);

    /// <summary>
    /// Upserts entities and replaces the document's mention and relation edges with the patch's (so a rerun gives the same
    /// graph), then refreshes the touched entities' mention counts.
    /// </summary>
    Task UpsertEntitiesAsync(Guid workspaceId, Guid graphId, EntityGraphPatch patch, CancellationToken ct);

    /// <summary>Nearest nodes with <paramref name="label"/> by cosine similarity, best first.</summary>
    Task<IReadOnlyList<ScoredNode>> VectorSearchAsync(Guid workspaceId, Guid graphId, string label, float[] vector, int topK, CancellationToken ct);

    /// <summary>Full-text search over the nodes' data (any of the query's words), by relevance.</summary>
    Task<IReadOnlyList<ScoredNode>> KeywordSearchAsync(Guid workspaceId, Guid graphId, string label, string query, int topK, CancellationToken ct);

    /// <summary>The nodes within <paramref name="depth"/> hops of <paramref name="nodeIds"/> and the edges between them.</summary>
    Task<Subgraph> NeighborhoodAsync(Guid workspaceId, Guid graphId, IReadOnlyList<Guid> nodeIds, int depth, int maxNodes, CancellationToken ct);

    // Additions to spec 11 §5 (implementation notes in spec 11 §9.1).

    /// <summary>Nodes by ID (missing ones are left out).</summary>
    Task<IReadOnlyList<GraphNode>> GetNodesAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> nodeIds, CancellationToken ct);

    /// <summary>All nodes with <paramref name="label"/>, oldest first; <paramref name="documentId"/> limits them to one document.</summary>
    IAsyncEnumerable<GraphNode> ListNodesAsync(Guid workspaceId, Guid graphId, string label, Guid? documentId, CancellationToken ct);

    /// <summary>Entities with the most edges, for the graph explorer's first view.</summary>
    Task<IReadOnlyList<GraphNode>> TopEntitiesAsync(Guid workspaceId, Guid graphId, int limit, CancellationToken ct);

    /// <summary>The entities that a document's chunks mention.</summary>
    Task<IReadOnlyList<Guid>> GetDocumentEntityIdsAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct);

    /// <summary>Deletes those of <paramref name="entityIds"/> that no chunk mentions; refreshes the others' mention counts.</summary>
    Task PruneEntitiesAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> entityIds, CancellationToken ct);

    /// <summary>For each entity, the chunks with a <c>MENTIONS</c> edge to it (at most <paramref name="maxPerEntity"/>).</summary>
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<Guid>>> GetMentioningChunksAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> entityIds, int maxPerEntity, CancellationToken ct);

    /// <summary>A document's entity subgraph: the entities its chunks mention, the mentions and its relations (for reindexing).</summary>
    Task<EntityGraphPatch> GetDocumentEntityGraphAsync(Guid workspaceId, Guid graphId, Guid documentId, CancellationToken ct);

    /// <summary>The <c>RELATES</c> edges from and to the entities.</summary>
    Task<IReadOnlyList<GraphEdge>> GetRelationsAsync(Guid workspaceId, Guid graphId, IReadOnlyCollection<Guid> entityIds, CancellationToken ct);
}

/// <summary>Node labels and edge types of the knowledge graph (spec 11 §4.1).</summary>
public static class KnowledgeLabels
{
    public const string Document = "Document";
    public const string Chunk = "Chunk";
    public const string Entity = "Entity";

    public const string HasChunk = "HAS_CHUNK";
    public const string Next = "NEXT";
    public const string Mentions = "MENTIONS";
    public const string Relates = "RELATES";

    /// <summary>The tag on a document's nodes and relation edges.</summary>
    public const string DocumentIdTag = "documentId";
}

/// <summary>A document's node and chunks, as <see cref="IKnowledgeGraphStore.ReplaceDocumentAsync"/> writes them.</summary>
public sealed record DocumentGraph(Guid DocumentNodeId, DocumentNodeData Document, IReadOnlyList<ChunkNode> Chunks);

/// <summary><c>Document</c> node data.</summary>
public sealed record DocumentNodeData(Guid DocumentId, string Title, string SourceKind, string? SourceUri, string MimeType, int? Pages);

/// <summary>A <c>Chunk</c> node with the embedding of its headings and text.</summary>
public sealed record ChunkNode(Guid ChunkId, ChunkNodeData Data, float[] Vector);

/// <summary><c>Chunk</c> node data.</summary>
public sealed record ChunkNodeData(
    Guid DocumentId,
    int Index,
    string Text,
    string[] Headings,
    int? Page,
    int CharStart,
    int CharEnd,
    int TokenCount);

/// <summary><c>Entity</c> node data.</summary>
public sealed record EntityNodeData(string Name, string NormalizedName, string Type, string Description, int MentionCount);

/// <summary>An entity to insert or update; <c>Vector</c> null keeps the stored embedding.</summary>
public sealed record EntityNode(Guid EntityId, EntityNodeData Data, float[]? Vector);

public sealed record MentionEdge(Guid ChunkId, Guid EntityId);

/// <summary>An <c>Entity -RELATES-> Entity</c> edge; it is tagged with the document it came from.</summary>
public sealed record RelationEdge(Guid SourceEntityId, Guid TargetEntityId, string Type, string Description, double Weight);

/// <summary>What one document's graph extraction adds (spec 11 §6.1 phase 5).</summary>
public sealed record EntityGraphPatch(Guid DocumentId, IReadOnlyList<EntityNode> Entities, IReadOnlyList<MentionEdge> Mentions, IReadOnlyList<RelationEdge> Relations);

/// <summary>A search hit: the node's ID, label and data, with its score (cosine similarity or text relevance).</summary>
public sealed record ScoredNode(Guid NodeId, string Label, double Score, JsonElement Data);

public sealed record GraphNode(Guid Id, string Label, string Name, JsonElement Data);

/// <summary>An edge; <c>Type</c> is one of the edge types in <see cref="KnowledgeLabels"/>.</summary>
public sealed record GraphEdge(Guid Id, Guid From, Guid To, string Type, JsonElement Data);

public sealed record Subgraph(IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges)
{
    public static Subgraph Empty { get; } = new([], []);
}
