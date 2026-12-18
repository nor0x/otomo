using Otomo.Core;
using Otomo.Durable;

namespace Otomo.Runtime.Knowledge;

// Domain changes of the knowledge ingestion and reindex tasks (spec 11 §6.1, spec 07 §5.6). The server's projection
// handler applies them to knowledge_documents and knowledge_bases in the durable commit's transaction.

/// <summary>A document moved to a pipeline phase (or failed); clears the error unless it failed.</summary>
public sealed record KnowledgeDocumentStatusChanged(Guid DocumentId, KnowledgeDocumentStatus Status, string? ErrorMessage = null);

/// <summary>A URL document's content was fetched and stored as a file.</summary>
public sealed record KnowledgeDocumentSourceStored(Guid DocumentId, Guid FileId);

/// <summary>Extraction found the document's title (applied only while the document has none).</summary>
public sealed record KnowledgeDocumentTitled(Guid DocumentId, string Title);

/// <summary>The document is in the graph: <c>Ready</c>, with its chunk count; the base's counters are recomputed.</summary>
public sealed record KnowledgeDocumentIndexed(Guid DocumentId, int ChunkCount, Guid GraphNodeId, DateTimeOffset At);

/// <summary>
/// A reindex finished (spec 11 §6.4): the base switches to the new graph and embedding model, the pending model and the
/// reindex task are cleared, and the documents point at their nodes in the new graph.
/// </summary>
public sealed record KnowledgeBaseReindexed(
    Guid KnowledgeBaseId, Guid TaskId, Guid GraphId, ModelRef EmbeddingModel, int EmbeddingDimensions, IReadOnlyList<KnowledgeDocumentNode> Documents);

public sealed record KnowledgeDocumentNode(Guid DocumentId, Guid GraphNodeId);

/// <summary>A reindex failed: the base keeps its graph and model and shows <c>Error</c>; the partial graph is removed by the next reindex or delete.</summary>
public sealed record KnowledgeBaseReindexFailed(Guid KnowledgeBaseId, Guid TaskId);

/// <summary>Realtime event data of <c>knowledge.document</c> (spec 03 §5.7).</summary>
public sealed record KnowledgeDocumentEventData(Guid KnowledgeBaseId, Guid DocumentId, KnowledgeDocumentStatus Status, string? ErrorMessage = null);

public static class KnowledgeEvents
{
    public const string Document = "knowledge.document";

    public static string Topic(Guid knowledgeBaseId) => $"knowledge:{knowledgeBaseId}";

    /// <summary>Projects a status change and emits its event in the same commit.</summary>
    public static void Status(CommitBuilder tx, Guid knowledgeBaseId, Guid documentId, KnowledgeDocumentStatus status, string? error = null)
    {
        ArgumentNullException.ThrowIfNull(tx);
        tx.Project(new KnowledgeDocumentStatusChanged(documentId, status, error));
        tx.Emit(Topic(knowledgeBaseId), Document, new KnowledgeDocumentEventData(knowledgeBaseId, documentId, status, error));
    }
}
