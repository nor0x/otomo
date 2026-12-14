using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Knowledge.Chunking;
using Otomo.Knowledge.Extraction;
using Otomo.Knowledge.Graph;
using Otomo.Providers;
using Otomo.Runtime.Tools.Builtin;

namespace Otomo.Runtime.Knowledge;

/// <summary>State of <c>otomo.knowledge.ingest</c>; the IDs of stored intermediate results make reruns skip finished work.</summary>
public sealed class KnowledgeIngestState
{
    public Guid DocumentId { get; set; }
    public Guid KnowledgeBaseId { get; set; }

    /// <summary>The <c>Document</c> node's ID in the graph (chosen when the task starts).</summary>
    public Guid DocumentNodeId { get; set; }

    /// <summary>A URL document's fetched content.</summary>
    public Guid? SourceFileId { get; set; }

    /// <summary>The extracted markdown (phase <c>extract</c>).</summary>
    public Guid? MarkdownFileId { get; set; }

    /// <summary>The chunk list (phase <c>chunk</c>).</summary>
    public Guid? ChunksFileId { get; set; }

    public int ChunkCount { get; set; }

    /// <summary>The document's title is a placeholder (file name, URL): a title found by extraction replaces it.</summary>
    public bool AutoTitle { get; set; }

    public string? Title { get; set; }

    /// <summary>The error an expected failure ends the task with; <c>OnAbortAsync</c> puts it on the document.</summary>
    public string? Error { get; set; }

    public string? MimeType { get; set; }
    public int? Pages { get; set; }
}

/// <summary>
/// <c>otomo.knowledge.ingest</c> (spec 11 §6.1), one per document: <c>extract</c> → <c>chunk</c> → <c>embed</c> →
/// <c>write</c> → (<c>graph</c>) → <c>finalize</c>. Every phase commits the document's status and a
/// <c>knowledge.document</c> event first. Intermediate results are files (extracted markdown, chunk list) whose IDs are in
/// the state; embeddings are memoized per batch of 64, so a rerun never pays for a batch twice. Expected errors (extraction,
/// fetch, limits) end the task <c>Failed</c> with the document's error message.
/// </summary>
public sealed class KnowledgeIngestTaskDefinition(ILogger<KnowledgeIngestTaskDefinition> log) : TaskDefinition<KnowledgeIngestState>
{
    public const string KindName = "otomo.knowledge.ingest";
    public const int EmbeddingBatchSize = 64;
    public static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(2);

    public override string Name => KindName;

    public override string InitialPhase => "extract";

    /// <summary>Extraction of a large document can take minutes (spec 11 §8: 5 minutes per document).</summary>
    public override TimeSpan LeaseDuration => TimeSpan.FromMinutes(2);

    public override IReadOnlyDictionary<string, PhaseHandler<KnowledgeIngestState>> Phases => field ??= new Dictionary<string, PhaseHandler<KnowledgeIngestState>>
    {
        ["extract"] = (ctx, ct) => GuardAsync(ctx, ExtractAsync, ct),
        ["chunk"] = (ctx, ct) => GuardAsync(ctx, ChunkAsync, ct),
        ["embed"] = (ctx, ct) => GuardAsync(ctx, EmbedAsync, ct),
        ["write"] = (ctx, ct) => GuardAsync(ctx, WriteAsync, ct),
        ["graph"] = (ctx, ct) => GuardAsync(ctx, GraphAsync, ct),
        ["finalize"] = (ctx, ct) => GuardAsync(ctx, FinalizeAsync, ct),
    };

    public static KnowledgeIngestState NewState(Guid documentId, Guid knowledgeBaseId) => new()
    {
        DocumentId = documentId,
        KnowledgeBaseId = knowledgeBaseId,
        DocumentNodeId = Guid.CreateVersion7(),
    };

    public override ValueTask OnAbortAsync(TaskContext<KnowledgeIngestState> ctx, AbortReason reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        // A cancelled ingestion belongs to a document that is being deleted or reingested: its status is theirs to set.
        if (reason == AbortReason.Failed)
        {
            KnowledgeEvents.Status(ctx.Tx, ctx.State.KnowledgeBaseId, ctx.State.DocumentId, KnowledgeDocumentStatus.Failed,
                ctx.State.Error ?? "Ingestion failed unexpectedly; see the server log. Reingest to try again.");
        }
        return default;
    }

    /// <summary>The phase, with expected errors turned into a failed document and logging scope set.</summary>
    private async Task<PhaseOutcome<KnowledgeIngestState>> GuardAsync(
        TaskContext<KnowledgeIngestState> ctx, Func<Phase, CancellationToken, Task<PhaseOutcome<KnowledgeIngestState>>> phase, CancellationToken ct)
    {
        using var scope = log.BeginScope(new Dictionary<string, object> { ["KnowledgeBaseId"] = ctx.State.KnowledgeBaseId, ["DocumentId"] = ctx.State.DocumentId });
        var store = ctx.Services.GetRequiredService<IRuntimeStore>();
        var document = await store.GetKnowledgeDocumentAsync(ctx.State.DocumentId, ct);
        var bases = await store.GetKnowledgeBasesAsync([ctx.State.KnowledgeBaseId], ct);
        if (document is null || bases.Count == 0)
        {
            return PhaseOutcome<KnowledgeIngestState>.Complete(ctx.State); // deleted meanwhile: nothing to do
        }
        try
        {
            return await phase(new Phase(ctx, document, bases[0]), ct);
        }
        catch (ModelCallException ex) when (!ex.IsTransient)
        {
            log.LogInformation("Ingestion of document {DocumentId} failed: embedding model error {Kind}", ctx.State.DocumentId, ex.Kind);
            ctx.State.Error = $"The embedding model failed: {ex.Message}";
            return PhaseOutcome<KnowledgeIngestState>.Fail(ctx.State, "embedding_failed", ctx.State.Error);
        }
        catch (OtomoException ex) when (ex is not ModelCallException && (ex.StatusCode < 500 || ex.StatusCode == 503))
        {
            log.LogInformation("Ingestion of document {DocumentId} failed: {ErrorCode}", ctx.State.DocumentId, ex.ErrorCode);
            ctx.State.Error = ex.Message;
            return PhaseOutcome<KnowledgeIngestState>.Fail(ctx.State, ex.ErrorCode, ex.Message);
        }
    }

    private sealed record Phase(TaskContext<KnowledgeIngestState> Ctx, KnowledgeDocument Document, KnowledgeBase Base)
    {
        public KnowledgeIngestState State => Ctx.State;

        public T Get<T>() where T : notnull => Ctx.Services.GetRequiredService<T>();

        public Guid WorkspaceId => Get<IWorkspaceContext>().WorkspaceId;

        /// <summary>Commits the status now, so the UI sees the phase while it runs.</summary>
        public Task StatusAsync(KnowledgeDocumentStatus status, CancellationToken ct) =>
            Document.Status == status && Ctx.IsRerun
                ? Task.CompletedTask
                : Ctx.CommitNowAsync(tx => KnowledgeEvents.Status(tx, Base.Id, Document.Id, status), ct: ct);
    }

    // ---- extract ---------------------------------------------------------------------------------------------------

    private async Task<PhaseOutcome<KnowledgeIngestState>> ExtractAsync(Phase p, CancellationToken ct)
    {
        var s = p.State;
        if (s.MarkdownFileId is not null)
        {
            return PhaseOutcome<KnowledgeIngestState>.Next("chunk", s);
        }
        await p.StatusAsync(KnowledgeDocumentStatus.Extracting, ct);
        var files = p.Get<IFileService>();
        var options = p.Get<IOptions<KnowledgeOptions>>().Value;

        var sourceFileId = p.Document.FileId != Guid.Empty ? p.Document.FileId : s.SourceFileId;
        if (sourceFileId is null)
        {
            // A URL document: fetch it once, store it, and checkpoint before extracting.
            sourceFileId = await FetchAsync(p, options, ct);
            s.SourceFileId = sourceFileId;
            await p.Ctx.CommitNowAsync(tx => tx.Project(new KnowledgeDocumentSourceStored(p.Document.Id, sourceFileId.Value)), s, ct);
        }

        var (file, stream) = await files.OpenAsync(sourceFileId.Value, ct);
        byte[] bytes;
        await using (stream)
        {
            if (file.SizeBytes > options.MaxDocumentBytes)
            {
                throw new OtomoException("document_too_large", $"The document is larger than {options.MaxDocumentMb} MB.");
            }
            using var buffer = new MemoryStream((int)Math.Min(file.SizeBytes, int.MaxValue));
            await stream.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }

        var extractor = p.Get<IDocumentExtractor>();
        var mimeType = MimeTypes.Resolve(file.MimeType, file.FileName);
        var extracted = await extractor.ExtractAsync(bytes, new ExtractionRequest(mimeType, file.FileName, ExtractOutput.Markdown, PageMarkers: true, Ocr: true), ct);
        if (string.IsNullOrWhiteSpace(extracted.Text))
        {
            throw new OtomoException("empty_document", "The document has no text to index.");
        }

        using var markdown = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(extracted.Text));
        var stored = await files.CreateAsync(markdown, $"{p.Document.Id:N}.md", "text/markdown", FileOrigin.Knowledge, ct);
        s.MarkdownFileId = stored.Id;
        s.MimeType = extracted.MimeType;
        s.Pages = extracted.PageCount;
        var candidates = s.AutoTitle
            ? new[] { extracted.Title, p.Document.Title, Path.GetFileNameWithoutExtension(file.FileName), p.Document.SourceUri }
            : [p.Document.Title, extracted.Title, Path.GetFileNameWithoutExtension(file.FileName), p.Document.SourceUri];
        s.Title = Cut(candidates.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim() ?? "Untitled", 300);
        if (s.Title != p.Document.Title)
        {
            p.Ctx.Tx.Project(new KnowledgeDocumentTitled(p.Document.Id, s.Title));
        }
        return PhaseOutcome<KnowledgeIngestState>.Next("chunk", s);
    }

    private static async Task<Guid> FetchAsync(Phase p, KnowledgeOptions options, CancellationToken ct)
    {
        if (!Uri.TryCreate(p.Document.SourceUri, UriKind.Absolute, out var uri) || !PublicHttpFetcher.IsHttpUrl(uri))
        {
            throw new OtomoException("invalid_url", "Only absolute http and https URLs can be added.");
        }
        var fetcher = p.Get<PublicHttpFetcher>();
        var response = await fetcher.GetAsync(uri, options.MaxDocumentBytes, FetchTimeout, ct);
        if (!response.IsSuccess)
        {
            throw new OtomoException("fetch_failed", $"{response.FinalUri} answered with status {response.StatusCode}.");
        }
        var fileName = FileNameFor(response.FinalUri, response.MediaType);
        using var content = new MemoryStream(response.Body);
        var file = await p.Get<IFileService>().CreateAsync(content, fileName, response.MediaType, FileOrigin.Knowledge, ct);
        return file.Id;
    }

    /// <summary>The URL's last path segment, or the host, with an extension that matches the media type.</summary>
    internal static string FileNameFor(Uri uri, string mediaType)
    {
        var name = Uri.UnescapeDataString(uri.Segments.LastOrDefault()?.Trim('/') ?? "");
        if (name.Length == 0)
        {
            name = uri.IdnHost;
        }
        var extension = MimeTypes.ExtensionFor(mediaType);
        return extension is not null && !name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name + extension : name;
    }

    // ---- chunk -----------------------------------------------------------------------------------------------------

    private async Task<PhaseOutcome<KnowledgeIngestState>> ChunkAsync(Phase p, CancellationToken ct)
    {
        var s = p.State;
        if (s.ChunksFileId is not null)
        {
            return PhaseOutcome<KnowledgeIngestState>.Next("embed", s);
        }
        await p.StatusAsync(KnowledgeDocumentStatus.Chunking, ct);
        var files = p.Get<IFileService>();
        var markdown = await ReadTextAsync(files, s.MarkdownFileId!.Value, ct);
        var chunks = MarkdownChunker.Chunk(markdown, p.Base.Chunking)
            .Select(c => new StoredChunk(Guid.CreateVersion7(), c.Index, c.Text, c.Headings, c.Page, c.CharStart, c.CharEnd, c.TokenCount))
            .ToList();
        if (chunks.Count == 0)
        {
            throw new OtomoException("empty_document", "The document has no text to index.");
        }
        using var json = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(chunks, OtomoJson.Options));
        var stored = await files.CreateAsync(json, $"{p.Document.Id:N}.chunks.json", "application/json", FileOrigin.Knowledge, ct);
        s.ChunksFileId = stored.Id;
        s.ChunkCount = chunks.Count;
        return PhaseOutcome<KnowledgeIngestState>.Next("embed", s);
    }

    // ---- embed -----------------------------------------------------------------------------------------------------

    private async Task<PhaseOutcome<KnowledgeIngestState>> EmbedAsync(Phase p, CancellationToken ct)
    {
        await p.StatusAsync(KnowledgeDocumentStatus.Embedding, ct);
        var chunks = await ReadChunksAsync(p, ct);
        _ = await EmbeddingsAsync(p, chunks, ct);
        return PhaseOutcome<KnowledgeIngestState>.Next("write", p.State);
    }

    /// <summary>
    /// All chunk vectors; each batch is memoized (<c>embed:&lt;batch&gt;:&lt;model&gt;</c>), so only missing batches are computed.
    /// The key names the embedding model, so a document whose ingestion straddles a reindex swap embeds again with the new one.
    /// </summary>
    private static async Task<float[][]> EmbeddingsAsync(Phase p, IReadOnlyList<StoredChunk> chunks, CancellationToken ct)
    {
        var vectors = new List<float[]>(chunks.Count);
        CheckedEmbeddings? generator = null;
        for (var batch = 0; batch * EmbeddingBatchSize < chunks.Count; batch++)
        {
            var inputs = chunks.Skip(batch * EmbeddingBatchSize).Take(EmbeddingBatchSize).Select(c => c.EmbeddingInput).ToList();
            var packed = await p.Ctx.MemoAsync($"embed:{batch}:{ModelKey(p.Base)}", async c =>
            {
                generator ??= new CheckedEmbeddings(await p.Get<IModelClientFactory>().GetEmbeddingGeneratorAsync(
                    p.Base.EmbeddingModel, new ModelCallContext(ModelPurpose.Embedding), c));
                return KnowledgeText.PackVectors(await generator.EmbedAsync(inputs, p.Base.EmbeddingDimensions, c));
            }, ct);
            vectors.AddRange(KnowledgeText.UnpackVectors(packed));
        }
        return [.. vectors];
    }

    private static string PreviousEntitiesKey(Phase p) => $"previous-entities:{p.Base.GraphId:N}";

    /// <summary>The base's embedding model and dimensions, as part of memo keys.</summary>
    private static string ModelKey(KnowledgeBase kb) => $"{kb.EmbeddingModel.ConnectionId:N}/{kb.EmbeddingModel.ModelId}/{kb.EmbeddingDimensions}";

    /// <summary>
    /// Takes the base's graph lock and checks that the base still uses the graph this phase loaded; after a reindex swap the
    /// phase must run again on the new graph (null).
    /// </summary>
    private static async Task<IDisposable?> LockCurrentGraphAsync(Phase p, CancellationToken ct)
    {
        var held = await p.Get<KnowledgeGraphLocks>().AcquireAsync(p.Base.GraphId, ct);
        var bases = await p.Get<IRuntimeStore>().GetKnowledgeBasesAsync([p.Base.Id], ct);
        if (bases.Count == 1 && bases[0].GraphId == p.Base.GraphId)
        {
            return held;
        }
        held.Dispose();
        return null;
    }

    /// <summary>The embedding generator with a dimension check.</summary>
    private sealed class CheckedEmbeddings(Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>> inner)
    {
        public async Task<float[][]> EmbedAsync(List<string> inputs, int dimensions, CancellationToken ct)
        {
            var result = await inner.GenerateAsync(inputs, cancellationToken: ct);
            var vectors = result.Select(e => e.Vector.ToArray()).ToArray();
            if (vectors.Length != inputs.Count)
            {
                throw new OtomoException("embedding_failed", $"The embedding model returned {vectors.Length} vectors for {inputs.Count} inputs.");
            }
            if (vectors.FirstOrDefault(v => v.Length != dimensions) is { } wrong)
            {
                throw new OtomoException("embedding_dimensions_mismatch",
                    $"The embedding model returned {wrong.Length} dimensions; the knowledge base uses {dimensions}. Reindex the knowledge base.");
            }
            return vectors;
        }
    }

    // ---- write -----------------------------------------------------------------------------------------------------

    private async Task<PhaseOutcome<KnowledgeIngestState>> WriteAsync(Phase p, CancellationToken ct)
    {
        var s = p.State;
        var chunks = await ReadChunksAsync(p, ct);
        var vectors = await EmbeddingsAsync(p, chunks, ct);
        var graph = p.Get<IKnowledgeGraphStore>();
        var workspace = p.WorkspaceId;
        // Entities the previous version of this document mentioned (in this graph); finalize prunes the ones nothing mentions any more.
        _ = await p.Ctx.MemoAsync(PreviousEntitiesKey(p), c => graph.GetDocumentEntityIdsAsync(workspace, p.Base.GraphId, p.Document.Id, c), ct);
        var title = s.Title ?? p.Document.Title;
        var documentGraph = new DocumentGraph(
            s.DocumentNodeId,
            new DocumentNodeData(p.Document.Id, title, p.Document.SourceKind.ToString(), p.Document.SourceUri, s.MimeType ?? "text/markdown", s.Pages),
            [.. chunks.Select((c, i) => new ChunkNode(c.Id,
                new ChunkNodeData(p.Document.Id, c.Index, c.Text, c.Headings, c.Page, c.CharStart, c.CharEnd, c.TokenCount), vectors[i]))]);
        using (var held = await LockCurrentGraphAsync(p, ct))
        {
            if (held is null)
            {
                return PhaseOutcome<KnowledgeIngestState>.Next("write", s); // the base moved to a new graph: write there
            }
            // Under the lock: documents ingested at the same time create the graph and its vector index once.
            await graph.EnsureGraphAsync(workspace, p.Base.GraphId, p.Base.EmbeddingDimensions, ct);
            await graph.ReplaceDocumentAsync(workspace, p.Base.GraphId, documentGraph, ct);
        }
        return PhaseOutcome<KnowledgeIngestState>.Next(p.Base.GraphExtraction.Enabled ? "graph" : "finalize", s);
    }

    // ---- graph ---------------------------------------------------------------------------------------------------

    private sealed class EntityAccumulator(string type, string normalized, string name)
    {
        public string Type { get; } = type;
        public string Normalized { get; } = normalized;
        public string Name { get; } = name;
        public List<string> Descriptions { get; } = [];
        public HashSet<Guid> Chunks { get; } = [];
    }

    /// <summary>
    /// Entities and relations per chunk (structured output, memoized per chunk, <c>GraphExtractionParallelism</c> at a time),
    /// resolved within the base by normalized name and type, with merged descriptions and embeddings of new or changed entities.
    /// </summary>
    private async Task<PhaseOutcome<KnowledgeIngestState>> GraphAsync(Phase p, CancellationToken ct)
    {
        await p.StatusAsync(KnowledgeDocumentStatus.ExtractingGraph, ct);
        var chunks = await ReadChunksAsync(p, ct);
        var settings = p.Base.GraphExtraction;
        var types = settings.EntityTypes is { Length: > 0 } configured ? configured : new GraphExtractionSettings().EntityTypes;
        var model = settings.Model ?? (await p.Get<IRuntimeStore>().GetWorkspaceAsync(ct))?.Settings.DefaultModel
            ?? throw new OtomoException("graph_model_missing", "Graph extraction needs a model: choose one in the knowledge base's settings.");
        var client = await p.Get<IModelClientFactory>().GetChatClientAsync(model, new ModelCallContext(ModelPurpose.GraphExtraction), ct);
        var parallelism = Math.Clamp(p.Get<IOptions<KnowledgeOptions>>().Value.GraphExtractionParallelism, 1, 16);

        var results = new ChunkExtraction[chunks.Count];
        using (var gate = new SemaphoreSlim(parallelism))
        {
            await Task.WhenAll(chunks.Select(async (chunk, i) =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    results[i] = await p.Ctx.MemoAsync($"graph:{i}", c => GraphModelAsync(() => GraphExtraction.ExtractAsync(client, chunk.Text, types, c)), ct);
                }
                finally
                {
                    gate.Release();
                }
            }));
        }

        // Entity resolution: the same normalized name and type is one entity across the whole base.
        var graphId = p.Base.GraphId;
        var entities = new Dictionary<Guid, EntityAccumulator>();
        var mentions = new HashSet<MentionEdge>();
        var relations = new Dictionary<(Guid, Guid, string), (int Weight, string Description)>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var local = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var e in results[i].Entities)
            {
                var normalized = GraphExtraction.Normalize(e.Name);
                var id = GraphExtraction.EntityId(graphId, e.Type, normalized);
                if (!entities.TryGetValue(id, out var acc))
                {
                    entities[id] = acc = new EntityAccumulator(e.Type, normalized, e.Name);
                }
                acc.Descriptions.Add(e.Description);
                acc.Chunks.Add(chunks[i].Id);
                local[normalized] = id;
                mentions.Add(new MentionEdge(chunks[i].Id, id));
            }
            foreach (var r in results[i].Relations)
            {
                if (local.TryGetValue(GraphExtraction.Normalize(r.Source), out var source) && local.TryGetValue(GraphExtraction.Normalize(r.Target), out var target))
                {
                    var key = (source, target, r.Type);
                    relations[key] = relations.TryGetValue(key, out var seen)
                        ? (seen.Weight + 1, seen.Description.Length > 0 ? seen.Description : r.Description)
                        : (1, r.Description);
                }
            }
        }

        var graph = p.Get<IKnowledgeGraphStore>();
        var workspace = p.WorkspaceId;
        // Entities are shared with other documents: read, merge and write them under the graph's lock (no lost merges).
        using var graphLock = await LockCurrentGraphAsync(p, ct);
        if (graphLock is null)
        {
            return PhaseOutcome<KnowledgeIngestState>.Next("write", p.State); // the base moved to a new graph: write the chunks there first
        }
        var stored = (await graph.GetNodesAsync(workspace, graphId, [.. entities.Keys], ct))
            .Where(n => n.Label == KnowledgeLabels.Entity)
            .ToDictionary(n => n.Id, n => n.Data.Deserialize<EntityNodeData>(OtomoJson.Options));
        var nodes = new List<EntityNode>();
        var toEmbed = new List<(Guid Id, string Input)>();
        foreach (var (id, acc) in entities.OrderBy(e => e.Key))
        {
            var existing = stored.GetValueOrDefault(id);
            var (description, needsSummary) = GraphExtraction.MergeDescriptions(existing?.Description, acc.Descriptions);
            var name = existing?.Name ?? acc.Name;
            if (needsSummary)
            {
                var text = description;
                description = await p.Ctx.MemoAsync($"summary:{id}:{KnowledgeText.Sha256Hex(text)[..16]}",
                    c => GraphModelAsync(() => GraphExtraction.SummarizeAsync(client, name, acc.Type, text, c)), ct);
            }
            nodes.Add(new EntityNode(id, new EntityNodeData(name, acc.Normalized, acc.Type, description, existing?.MentionCount ?? 0), null));
            if (existing is null || existing.Description != description)
            {
                toEmbed.Add((id, GraphExtraction.EmbeddingInput(name, description)));
            }
        }
        var vectors = await EmbedEntitiesAsync(p, toEmbed, ct);
        nodes = [.. nodes.Select(n => vectors.TryGetValue(n.EntityId, out var v) ? n with { Vector = v } : n)];

        await graph.UpsertEntitiesAsync(workspace, graphId, new EntityGraphPatch(
            p.Document.Id,
            nodes,
            [.. mentions],
            [.. relations.Select(r => new RelationEdge(r.Key.Item1, r.Key.Item2, r.Key.Item3, r.Value.Description, r.Value.Weight))]), ct);
        return PhaseOutcome<KnowledgeIngestState>.Next("finalize", p.State);
    }

    /// <summary>A non-transient error of the extraction model fails the document with its own message; transient ones are retried.</summary>
    private static async Task<T> GraphModelAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ModelCallException ex) when (!ex.IsTransient)
        {
            throw new OtomoException("graph_extraction_failed", $"The graph extraction model failed: {ex.Message}", 422);
        }
    }

    /// <summary>Entity vectors in batches, memoized by the batch's inputs (which depend on what the base already holds).</summary>
    private static async Task<Dictionary<Guid, float[]>> EmbedEntitiesAsync(Phase p, List<(Guid Id, string Input)> items, CancellationToken ct)
    {
        var result = new Dictionary<Guid, float[]>();
        CheckedEmbeddings? generator = null;
        foreach (var batch in items.Chunk(EmbeddingBatchSize))
        {
            var inputs = batch.Select(b => b.Input).ToList();
            var key = $"entity-embed:{ModelKey(p.Base)}:" + KnowledgeText.Sha256Hex(string.Join("\u0000", batch.Select(b => $"{b.Id:N}={b.Input}")))[..32];
            var packed = await p.Ctx.MemoAsync(key, async c =>
            {
                generator ??= new CheckedEmbeddings(await p.Get<IModelClientFactory>().GetEmbeddingGeneratorAsync(
                    p.Base.EmbeddingModel, new ModelCallContext(ModelPurpose.Embedding), c));
                return KnowledgeText.PackVectors(await generator.EmbedAsync(inputs, p.Base.EmbeddingDimensions, c));
            }, ct);
            var vectors = KnowledgeText.UnpackVectors(packed);
            for (var i = 0; i < batch.Length; i++)
            {
                result[batch[i].Id] = vectors[i];
            }
        }
        return result;
    }

    // ---- finalize --------------------------------------------------------------------------------------------------

    private async Task<PhaseOutcome<KnowledgeIngestState>> FinalizeAsync(Phase p, CancellationToken ct)
    {
        var s = p.State;
        var graph = p.Get<IKnowledgeGraphStore>();
        var previous = await p.Ctx.MemoAsync<IReadOnlyList<Guid>>(PreviousEntitiesKey(p), _ => Task.FromResult<IReadOnlyList<Guid>>([]), ct);
        if (previous.Count > 0)
        {
            using (await p.Get<KnowledgeGraphLocks>().AcquireAsync(p.Base.GraphId, ct))
            {
                await graph.PruneEntitiesAsync(p.WorkspaceId, p.Base.GraphId, previous, ct);
            }
        }
        p.Ctx.Tx.Project(new KnowledgeDocumentIndexed(p.Document.Id, s.ChunkCount, s.DocumentNodeId, p.Ctx.Time.GetUtcNow()));
        p.Ctx.Tx.Emit(KnowledgeEvents.Topic(p.Base.Id), KnowledgeEvents.Document,
            new KnowledgeDocumentEventData(p.Base.Id, p.Document.Id, KnowledgeDocumentStatus.Ready));
        return PhaseOutcome<KnowledgeIngestState>.Complete(s);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private static async Task<IReadOnlyList<StoredChunk>> ReadChunksAsync(Phase p, CancellationToken ct)
    {
        var (_, stream) = await p.Get<IFileService>().OpenAsync(p.State.ChunksFileId!.Value, ct);
        await using (stream)
        {
            return await JsonSerializer.DeserializeAsync<List<StoredChunk>>(stream, OtomoJson.Options, ct) ?? [];
        }
    }

    private static async Task<string> ReadTextAsync(IFileService files, Guid fileId, CancellationToken ct)
    {
        var (_, stream) = await files.OpenAsync(fileId, ct);
        await using (stream)
        {
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
            return await reader.ReadToEndAsync(ct);
        }
    }

    private static string Cut(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>Media types of knowledge sources.</summary>
public static class MimeTypes
{
    private static readonly Dictionary<string, string> ByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".md"] = "text/markdown",
        [".markdown"] = "text/markdown",
        [".txt"] = "text/plain",
        [".html"] = "text/html",
        [".htm"] = "text/html",
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".csv"] = "text/csv",
        [".json"] = "application/json",
        [".epub"] = "application/epub+zip",
        [".odt"] = "application/vnd.oasis.opendocument.text",
        [".rtf"] = "application/rtf",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
    };

    /// <summary>The stored type, or one from the file extension when the stored type is generic.</summary>
    public static string Resolve(string? mimeType, string? fileName)
    {
        var type = mimeType?.Split(';')[0].Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(type) && type != "application/octet-stream")
        {
            return type;
        }
        return ByExtension.GetValueOrDefault(Path.GetExtension(fileName ?? "")) ?? "application/octet-stream";
    }

    public static string? ExtensionFor(string mediaType)
    {
        var type = mediaType.Split(';')[0].Trim().ToLowerInvariant();
        return type == "text/html" ? ".html" : ByExtension.FirstOrDefault(p => p.Value == type).Key;
    }
}
