using Microsoft.EntityFrameworkCore;
using Otomo.Core;
using Otomo.Persistence;
using Otomo.Runtime.Knowledge;

namespace Otomo.Server.Knowledge;

/// <summary>
/// Applies the knowledge tasks' projection changes (spec 11 §6.1) inside the durable commit's transaction. A document that
/// was deleted meanwhile is skipped. Base counters are written with <c>ExecuteUpdate</c>, so they neither change the base's
/// ETag nor conflict with a user editing its settings.
/// </summary>
internal static class KnowledgeProjections
{
    public const int MaxTitleLength = 300;
    public const int MaxErrorLength = 2000;

    public static async Task<bool> TryApplyAsync(object change, OtomoDbContext db, CancellationToken ct)
    {
        switch (change)
        {
            case KnowledgeDocumentStatusChanged c:
                if (await db.KnowledgeDocuments.FindAsync([c.DocumentId], ct) is { } document)
                {
                    document.Status = c.Status;
                    document.ErrorMessage = c.Status == KnowledgeDocumentStatus.Failed ? Cut(c.ErrorMessage ?? "Ingestion failed.", MaxErrorLength) : null;
                }
                return true;

            case KnowledgeDocumentSourceStored c:
                if (await db.KnowledgeDocuments.FindAsync([c.DocumentId], ct) is { } fetched)
                {
                    fetched.FileId = c.FileId;
                }
                return true;

            case KnowledgeDocumentTitled c:
                if (await db.KnowledgeDocuments.FindAsync([c.DocumentId], ct) is { } titled && !string.IsNullOrWhiteSpace(c.Title))
                {
                    titled.Title = Cut(c.Title.Trim(), MaxTitleLength);
                }
                return true;

            case KnowledgeDocumentIndexed c:
                if (await db.KnowledgeDocuments.FindAsync([c.DocumentId], ct) is { } indexed)
                {
                    indexed.Status = KnowledgeDocumentStatus.Ready;
                    indexed.ErrorMessage = null;
                    indexed.ChunkCount = c.ChunkCount;
                    indexed.GraphNodeId = c.GraphNodeId;
                    indexed.IndexedAt = c.At;
                    await UpdateCountersAsync(db, indexed.KnowledgeBaseId, (indexed.Id, c.ChunkCount), ct);
                }
                return true;

            case KnowledgeBaseReindexed c:
                // Only the reindex the base is waiting for may swap; the settings changed, so the ETag changes too.
                var swapped = await db.KnowledgeBases.Where(k => k.Id == c.KnowledgeBaseId && k.ReindexTaskId == c.TaskId).ExecuteUpdateAsync(u => u
                    .SetProperty(k => k.GraphId, c.GraphId)
                    .SetProperty(k => k.EmbeddingModel, c.EmbeddingModel)
                    .SetProperty(k => k.EmbeddingDimensions, c.EmbeddingDimensions)
                    .SetProperty(k => k.PendingEmbeddingModel, (ModelRef?)null)
                    .SetProperty(k => k.PendingEmbeddingDimensions, (int?)null)
                    .SetProperty(k => k.PendingGraphId, (Guid?)null)
                    .SetProperty(k => k.ReindexTaskId, (Guid?)null)
                    .SetProperty(k => k.Status, KnowledgeBaseStatus.Ready)
                    .SetProperty(k => k.ConcurrencyStamp, k => k.ConcurrencyStamp + 1), ct);
                if (swapped > 0)
                {
                    foreach (var node in c.Documents)
                    {
                        if (await db.KnowledgeDocuments.FindAsync([node.DocumentId], ct) is { } moved)
                        {
                            moved.GraphNodeId = node.GraphNodeId;
                        }
                    }
                }
                return true;

            case KnowledgeBaseReindexFailed c:
                await db.KnowledgeBases.Where(k => k.Id == c.KnowledgeBaseId && k.ReindexTaskId == c.TaskId).ExecuteUpdateAsync(u => u
                    .SetProperty(k => k.ReindexTaskId, (Guid?)null)
                    .SetProperty(k => k.Status, KnowledgeBaseStatus.Error), ct);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Recomputes <c>DocumentCount</c> (all documents) and <c>ChunkCount</c> (chunks of ready documents) of a base.
    /// <paramref name="pending"/> is a document whose new chunk count is not saved yet.
    /// </summary>
    public static async Task UpdateCountersAsync(OtomoDbContext db, Guid knowledgeBaseId, (Guid DocumentId, int Chunks)? pending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var documents = db.KnowledgeDocuments.Where(d => d.KnowledgeBaseId == knowledgeBaseId);
        var count = await documents.CountAsync(ct);
        var excluded = pending?.DocumentId ?? Guid.Empty;
        var chunks = await documents.Where(d => d.Status == KnowledgeDocumentStatus.Ready && d.Id != excluded).SumAsync(d => d.ChunkCount, ct)
            + (pending?.Chunks ?? 0);
        await db.KnowledgeBases.Where(k => k.Id == knowledgeBaseId)
            .ExecuteUpdateAsync(u => u.SetProperty(k => k.DocumentCount, count).SetProperty(k => k.ChunkCount, chunks), ct);
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
