using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Knowledge.Graph;
using Otomo.Knowledge.Retrieval;
using Otomo.Persistence;
using Otomo.Providers;
using Otomo.Runtime.Knowledge;
using Otomo.Runtime.Tools.Builtin;

namespace Otomo.Server.Knowledge;

/// <summary>
/// The knowledge area on the database and the durable harness (spec 11): adds documents and starts their ingestion tasks,
/// reingests, deletes, and searches. Scoped; every query goes through the workspace filter.
/// </summary>
public sealed partial class KnowledgeService(
    OtomoDbContext db,
    IFileService files,
    DurableHarness harness,
    KnowledgeIngestTaskDefinition ingestTask,
    KnowledgeReindexTaskDefinition reindexTask,
    KnowledgeRetriever retriever,
    IKnowledgeGraphStore graph,
    KnowledgeGraphLocks locks,
    IModelCatalog catalog,
    IModelClientFactory models,
    IReferenceGuard references,
    IOptions<KnowledgeOptions> options) : IKnowledgeService
{
    public const int MaxTitleLength = 300;
    public const int MaxUrlLength = 2000;

    public Task<KnowledgeDocument> AddFileAsync(Guid knowledgeBaseId, Guid fileId, string? title, CancellationToken ct) =>
        AddFileAsync(knowledgeBaseId, fileId, title, KnowledgeSourceKind.Upload, null, ct);

    /// <summary>A stored file as a document; <paramref name="sourceKind"/> <c>Artifact</c> for "Add to knowledge base" (spec 14 §5.5).</summary>
    public async Task<KnowledgeDocument> AddFileAsync(
        Guid knowledgeBaseId, Guid fileId, string? title, KnowledgeSourceKind sourceKind, string? sourceUri, CancellationToken ct)
    {
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var file = await files.GetAsync(fileId, ct);
        if (file.SizeBytes > options.Value.MaxDocumentBytes)
        {
            throw new OtomoException("document_too_large", $"The document is larger than {options.Value.MaxDocumentMb} MB.");
        }
        var autoTitle = string.IsNullOrWhiteSpace(title);
        var name = autoTitle ? Path.GetFileNameWithoutExtension(file.FileName) : title!.Trim();
        return await AddAsync(kb, new KnowledgeDocument
        {
            KnowledgeBaseId = kb.Id,
            Title = Cut(name.Length == 0 ? file.FileName : name, MaxTitleLength),
            SourceKind = sourceKind,
            SourceUri = sourceUri,
            FileId = file.Id,
            ContentHash = file.BlobHash,
        }, autoTitle, ct);
    }

    public async Task<KnowledgeDocument> AddUrlAsync(Guid knowledgeBaseId, string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || !PublicHttpFetcher.IsHttpUrl(uri))
        {
            throw OtomoException.Validation("invalid_url", "Enter an absolute http or https URL.");
        }
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        return await AddAsync(kb, new KnowledgeDocument
        {
            KnowledgeBaseId = kb.Id,
            Title = Cut(uri.IdnHost + uri.AbsolutePath.TrimEnd('/'), MaxTitleLength),
            SourceKind = KnowledgeSourceKind.Url,
            SourceUri = uri.AbsoluteUri,
            ContentHash = KnowledgeText.UrlHash(uri),
        }, autoTitle: true, ct);
    }

    public async Task<KnowledgeDocument> AddTextAsync(Guid knowledgeBaseId, string title, string markdown, KnowledgeSourceKind kind, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw OtomoException.Validation("title_required", "A title is required.");
        }
        if (string.IsNullOrWhiteSpace(markdown))
        {
            throw OtomoException.Validation("content_required", "The text is empty.");
        }
        var bytes = Encoding.UTF8.GetBytes(markdown);
        if (bytes.Length > options.Value.MaxDocumentBytes)
        {
            throw new OtomoException("document_too_large", $"The document is larger than {options.Value.MaxDocumentMb} MB.");
        }
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var hash = KnowledgeText.Sha256Hex(bytes);
        if (await FindByHashAsync(kb.Id, hash, ct) is { } existing)
        {
            return existing;
        }
        title = Cut(title.Trim(), MaxTitleLength);
        using var content = new MemoryStream(bytes);
        var file = await files.CreateAsync(content, title + ".md", "text/markdown", FileOrigin.Knowledge, ct);
        return await AddAsync(kb, new KnowledgeDocument
        {
            KnowledgeBaseId = kb.Id,
            Title = title,
            SourceKind = kind,
            FileId = file.Id,
            ContentHash = hash,
        }, autoTitle: false, ct);
    }

    /// <summary>Restarts ingestion of a document (spec 11 §6.1 "Reingest"); a running ingestion is cancelled first.</summary>
    public async Task<KnowledgeDocument> ReingestAsync(Guid knowledgeBaseId, Guid documentId, CancellationToken ct)
    {
        var kb = await GetBaseAsync(knowledgeBaseId, ct);
        var document = await db.KnowledgeDocuments.FirstOrDefaultAsync(d => d.Id == documentId && d.KnowledgeBaseId == kb.Id, ct)
            ?? throw OtomoException.NotFound("document_not_found", "The document does not exist.");
        await CancelIngestAsync(document, "The document is being reingested.", ct);
        var taskId = Guid.CreateVersion7();
        document.Status = KnowledgeDocumentStatus.Pending;
        document.ErrorMessage = null;
        document.IngestTaskId = taskId;
        await db.SaveChangesAsync(ct);
        await StartIngestAsync(kb.Id, document.Id, taskId, autoTitle: false, ct);
        return document;
    }

    /// <summary>Hybrid retrieval over the given bases of this workspace (spec 11 §6.2); unknown IDs are ignored.</summary>
    public async Task<KnowledgeSearchResult> SearchAsync(KnowledgeQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        var ids = query.KnowledgeBaseIds.Distinct().ToList();
        if (ids.Count == 0 || string.IsNullOrWhiteSpace(query.Text))
        {
            return KnowledgeSearchResult.Empty;
        }
        var bases = await db.KnowledgeBases.AsNoTracking().Where(b => ids.Contains(b.Id)).ToListAsync(ct);
        return await retriever.SearchAsync(db.Workspace.WorkspaceId, [.. bases.OrderBy(b => ids.IndexOf(b.Id))], query.Text, query.TopK, query.Mode, TitlesAsync, ct);
    }

    private async Task<IReadOnlyDictionary<Guid, string>> TitlesAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        var ids = documentIds.ToList();
        return await db.KnowledgeDocuments.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Title, ct);
    }

    /// <summary>
    /// Starts a reindex (spec 11 §6.4) into a new graph with the pending (or current) embedding model; 409 while one runs.
    /// A graph a failed reindex left behind is deleted first.
    /// </summary>
    public async Task ReindexAsync(Guid knowledgeBaseId, CancellationToken ct)
    {
        var kb = await db.KnowledgeBases.FirstOrDefaultAsync(k => k.Id == knowledgeBaseId, ct)
            ?? throw OtomoException.NotFound("knowledge_base_not_found", "The knowledge base does not exist.");
        if (kb.ReindexTaskId is not null)
        {
            throw OtomoException.Conflict("reindex_running", "A reindex of this knowledge base is already running.");
        }
        if (kb.PendingGraphId is { } stale)
        {
            using (await locks.AcquireAsync(stale, ct))
            {
                await graph.DeleteGraphAsync(db.Workspace.WorkspaceId, stale, ct);
            }
        }
        var taskId = Guid.CreateVersion7();
        var state = new KnowledgeReindexState
        {
            KnowledgeBaseId = kb.Id,
            GraphId = Guid.CreateVersion7(),
            OldGraphId = kb.GraphId,
            Model = kb.PendingEmbeddingModel ?? kb.EmbeddingModel,
            Dimensions = kb.PendingEmbeddingDimensions ?? kb.EmbeddingDimensions,
        };
        kb.PendingGraphId = state.GraphId;
        kb.ReindexTaskId = taskId;
        kb.Status = KnowledgeBaseStatus.Indexing;
        await db.SaveChangesAsync(ct);
        await harness.CommitAsync(tx => tx.StartTask(reindexTask, state, new StartTaskOptions(TaskId: taskId)), ct);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    internal async Task<KnowledgeBase> GetBaseAsync(Guid id, CancellationToken ct) =>
        await db.KnowledgeBases.AsNoTracking().FirstOrDefaultAsync(k => k.Id == id, ct)
        ?? throw OtomoException.NotFound("knowledge_base_not_found", "The knowledge base does not exist.");

    private async Task<KnowledgeDocument?> FindByHashAsync(Guid knowledgeBaseId, string hash, CancellationToken ct) =>
        await db.KnowledgeDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.KnowledgeBaseId == knowledgeBaseId && d.ContentHash == hash, ct);

    /// <summary>
    /// Inserts the document (or returns the base's document with the same content) and starts its ingestion task. The row
    /// is saved first: the unique (base, content hash) index decides races between identical uploads.
    /// </summary>
    private async Task<KnowledgeDocument> AddAsync(KnowledgeBase kb, KnowledgeDocument document, bool autoTitle, CancellationToken ct)
    {
        if (await FindByHashAsync(kb.Id, document.ContentHash, ct) is { } existing)
        {
            return existing;
        }
        var taskId = Guid.CreateVersion7();
        document.Status = KnowledgeDocumentStatus.Pending;
        document.IngestTaskId = taskId;
        db.KnowledgeDocuments.Add(document);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.Entry(document).State = EntityState.Detached;
            if (await FindByHashAsync(kb.Id, document.ContentHash, ct) is { } raced)
            {
                return raced;
            }
            throw;
        }
        await KnowledgeProjections.UpdateCountersAsync(db, kb.Id, null, ct);
        await StartIngestAsync(kb.Id, document.Id, taskId, autoTitle, ct);
        return document;
    }

    private Task StartIngestAsync(Guid knowledgeBaseId, Guid documentId, Guid taskId, bool autoTitle, CancellationToken ct) =>
        harness.CommitAsync(tx =>
        {
            var state = KnowledgeIngestTaskDefinition.NewState(documentId, knowledgeBaseId);
            state.AutoTitle = autoTitle;
            tx.StartTask(ingestTask, state, new StartTaskOptions(TaskId: taskId));
            tx.Emit(KnowledgeEvents.Topic(knowledgeBaseId), KnowledgeEvents.Document,
                new KnowledgeDocumentEventData(knowledgeBaseId, documentId, KnowledgeDocumentStatus.Pending));
        }, ct);

    private async Task CancelIngestAsync(KnowledgeDocument document, string reason, CancellationToken ct)
    {
        if (document.IngestTaskId is { } taskId)
        {
            await harness.CancelTaskAsync(taskId, reason, ct);
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}
