using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Knowledge.Graph;
using Otomo.Providers;

namespace Otomo.Runtime.Knowledge;

/// <summary>State of <c>otomo.knowledge.reindex</c>.</summary>
public sealed class KnowledgeReindexState
{
    public Guid KnowledgeBaseId { get; set; }

    /// <summary>The graph being filled; it replaces <see cref="OldGraphId"/> at the swap.</summary>
    public Guid GraphId { get; set; }

    public Guid OldGraphId { get; set; }
    public ModelRef Model { get; set; } = new(Guid.Empty, "");
    public int Dimensions { get; set; }

    /// <summary>Document ID → the version that was copied (its ingestion task and status); a changed version is copied again.</summary>
    public Dictionary<Guid, string> Copied { get; set; } = [];

    /// <summary>Document ID → its <c>Document</c> node in the new graph (documents that had chunks).</summary>
    public Dictionary<Guid, Guid> DocumentNodes { get; set; } = [];

    public string? Error { get; set; }
}

/// <summary>
/// <c>otomo.knowledge.reindex</c> (spec 11 §6.4): copies every document's stored chunk texts and its entities into a new
/// graph, embedded with the base's pending (or current) model; search and ingestion keep using the old graph meanwhile.
/// <c>copy</c> → <c>swap</c> (under the graph lock: copy what changed meanwhile, then switch the base to the new graph and
/// model in one commit) → <c>cleanup</c> (delete the old graph). Embeddings are memoized per document version and batch.
/// </summary>
public sealed class KnowledgeReindexTaskDefinition(ILogger<KnowledgeReindexTaskDefinition> log) : TaskDefinition<KnowledgeReindexState>
{
    public const string KindName = "otomo.knowledge.reindex";

    public override string Name => KindName;

    public override string InitialPhase => "copy";

    public override TimeSpan LeaseDuration => TimeSpan.FromMinutes(2);

    public override IReadOnlyDictionary<string, PhaseHandler<KnowledgeReindexState>> Phases => field ??= new Dictionary<string, PhaseHandler<KnowledgeReindexState>>
    {
        ["copy"] = (ctx, ct) => GuardAsync(ctx, CopyAsync, ct),
        ["swap"] = (ctx, ct) => GuardAsync(ctx, SwapAsync, ct),
        ["cleanup"] = CleanupAsync,
    };

    public override ValueTask OnAbortAsync(TaskContext<KnowledgeReindexState> ctx, AbortReason reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (reason == AbortReason.Failed)
        {
            ctx.Tx.Project(new KnowledgeBaseReindexFailed(ctx.State.KnowledgeBaseId, ctx.TaskId));
        }
        return default;
    }

    private sealed record Run(TaskContext<KnowledgeReindexState> Ctx, KnowledgeBase Base)
    {
        public KnowledgeReindexState State => Ctx.State;

        public T Get<T>() where T : notnull => Ctx.Services.GetRequiredService<T>();

        public Guid WorkspaceId => Get<IWorkspaceContext>().WorkspaceId;
    }

    private async Task<PhaseOutcome<KnowledgeReindexState>> GuardAsync(
        TaskContext<KnowledgeReindexState> ctx, Func<Run, CancellationToken, Task<PhaseOutcome<KnowledgeReindexState>>> phase, CancellationToken ct)
    {
        using var scope = log.BeginScope(new Dictionary<string, object> { ["KnowledgeBaseId"] = ctx.State.KnowledgeBaseId });
        var bases = await ctx.Services.GetRequiredService<IRuntimeStore>().GetKnowledgeBasesAsync([ctx.State.KnowledgeBaseId], ct);
        if (bases.Count == 0 || bases[0].ReindexTaskId != ctx.TaskId)
        {
            return PhaseOutcome<KnowledgeReindexState>.Complete(ctx.State); // deleted, or another reindex took over
        }
        try
        {
            return await phase(new Run(ctx, bases[0]), ct);
        }
        catch (ModelCallException ex) when (!ex.IsTransient)
        {
            log.LogInformation("Reindex of knowledge base {KnowledgeBaseId} failed: embedding model error {Kind}", ctx.State.KnowledgeBaseId, ex.Kind);
            ctx.State.Error = $"The embedding model failed: {ex.Message}";
            return PhaseOutcome<KnowledgeReindexState>.Fail(ctx.State, "embedding_failed", ctx.State.Error);
        }
        catch (OtomoException ex) when (ex is not ModelCallException && ex.StatusCode < 500)
        {
            ctx.State.Error = ex.Message;
            return PhaseOutcome<KnowledgeReindexState>.Fail(ctx.State, ex.ErrorCode, ex.Message);
        }
    }

    private static async Task<PhaseOutcome<KnowledgeReindexState>> CopyAsync(Run r, CancellationToken ct)
    {
        var s = r.State;
        await r.Get<IKnowledgeGraphStore>().EnsureGraphAsync(r.WorkspaceId, s.GraphId, s.Dimensions, ct);
        foreach (var document in await r.Get<IRuntimeStore>().ListKnowledgeDocumentsAsync(s.KnowledgeBaseId, ct))
        {
            if (s.Copied.GetValueOrDefault(document.Id) != CopyVersion(document))
            {
                await CopyDocumentAsync(r, document, ct);
                await r.Ctx.CommitNowAsync(_ => { }, s, ct); // progress: a rerun continues after this document
            }
        }
        return PhaseOutcome<KnowledgeReindexState>.Next("swap", s);
    }

    private static async Task<PhaseOutcome<KnowledgeReindexState>> SwapAsync(Run r, CancellationToken ct)
    {
        var s = r.State;
        var graph = r.Get<IKnowledgeGraphStore>();
        // Ingestion writes to the old graph under its lock: holding it, nothing changes there until the base points elsewhere.
        using (await r.Get<KnowledgeGraphLocks>().AcquireAsync(s.OldGraphId, ct))
        {
            var documents = await r.Get<IRuntimeStore>().ListKnowledgeDocumentsAsync(s.KnowledgeBaseId, ct);
            foreach (var document in documents.Where(d => s.Copied.GetValueOrDefault(d.Id) != CopyVersion(d)))
            {
                await CopyDocumentAsync(r, document, ct);
            }
            var existing = documents.Select(d => d.Id).ToHashSet();
            foreach (var gone in s.Copied.Keys.Where(id => !existing.Contains(id)).ToList())
            {
                await graph.DeleteDocumentAsync(r.WorkspaceId, s.GraphId, gone, ct);
                s.Copied.Remove(gone);
                s.DocumentNodes.Remove(gone);
            }
            await r.Ctx.CommitNowAsync(tx => tx.Project(new KnowledgeBaseReindexed(
                s.KnowledgeBaseId, r.Ctx.TaskId, s.GraphId, s.Model, s.Dimensions,
                [.. s.DocumentNodes.Select(d => new KnowledgeDocumentNode(d.Key, d.Value))])), s, ct);
        }
        return PhaseOutcome<KnowledgeReindexState>.Next("cleanup", s);
    }

    private static async Task<PhaseOutcome<KnowledgeReindexState>> CleanupAsync(TaskContext<KnowledgeReindexState> ctx, CancellationToken ct)
    {
        var s = ctx.State;
        var workspace = ctx.Services.GetRequiredService<IWorkspaceContext>().WorkspaceId;
        using (await ctx.Services.GetRequiredService<KnowledgeGraphLocks>().AcquireAsync(s.OldGraphId, ct))
        {
            await ctx.Services.GetRequiredService<IKnowledgeGraphStore>().DeleteGraphAsync(workspace, s.OldGraphId, ct);
        }
        return PhaseOutcome<KnowledgeReindexState>.Complete(s);
    }

    /// <summary>
    /// Copies one document from the old graph: its chunks (same texts, new vectors, derived IDs), its entities (re-embedded,
    /// resolved in the new graph) with its mentions and relations. A document without chunks there (not written yet, or
    /// failed) is only noted; the swap looks at it again if it changes.
    /// </summary>
    private static async Task CopyDocumentAsync(Run r, KnowledgeDocument document, CancellationToken ct)
    {
        var s = r.State;
        var version = CopyVersion(document);
        var graph = r.Get<IKnowledgeGraphStore>();
        var workspace = r.WorkspaceId;
        var chunks = new List<(Guid Id, ChunkNodeData Data)>();
        await foreach (var node in graph.ListNodesAsync(workspace, s.OldGraphId, KnowledgeLabels.Chunk, document.Id, ct))
        {
            if (node.Data.Deserialize<ChunkNodeData>(OtomoJson.Options) is { } data)
            {
                chunks.Add((node.Id, data));
            }
        }
        if (chunks.Count == 0)
        {
            await graph.DeleteDocumentAsync(workspace, s.GraphId, document.Id, ct);
            s.DocumentNodes.Remove(document.Id);
            s.Copied[document.Id] = version;
            return;
        }
        chunks = [.. chunks.OrderBy(c => c.Data.Index)];
        DocumentNodeData? documentData = null;
        await foreach (var node in graph.ListNodesAsync(workspace, s.OldGraphId, KnowledgeLabels.Document, document.Id, ct))
        {
            documentData = node.Data.Deserialize<DocumentNodeData>(OtomoJson.Options);
        }
        documentData ??= new DocumentNodeData(document.Id, document.Title, document.SourceKind.ToString(), document.SourceUri, "text/markdown", null);

        var vectors = await EmbedAsync(r, $"chunks:{document.Id:N}:{version}", [.. chunks.Select(c => KnowledgeText.EmbeddingInput(c.Data.Headings, c.Data.Text))], ct);
        var documentNodeId = KnowledgeIds.Derive(s.GraphId, document.Id);
        var copy = new DocumentGraph(documentNodeId, documentData with { Title = document.Title },
            [.. chunks.Select((c, i) => new ChunkNode(KnowledgeIds.Derive(s.GraphId, c.Id), c.Data, vectors[i]))]);

        var old = await graph.GetDocumentEntityGraphAsync(workspace, s.OldGraphId, document.Id, ct);
        var ids = old.Entities.ToDictionary(e => e.EntityId, e => GraphExtraction.EntityId(s.GraphId, e.Data.Type, e.Data.NormalizedName));
        var entityVectors = await EmbedAsync(r, $"entities:{document.Id:N}:{version}",
            [.. old.Entities.Select(e => GraphExtraction.EmbeddingInput(e.Data.Name, e.Data.Description))], ct);
        var patch = new EntityGraphPatch(
            document.Id,
            [.. old.Entities.Select((e, i) => new EntityNode(ids[e.EntityId], e.Data, entityVectors[i]))],
            [.. old.Mentions.Where(m => ids.ContainsKey(m.EntityId)).Select(m => new MentionEdge(KnowledgeIds.Derive(s.GraphId, m.ChunkId), ids[m.EntityId]))],
            [.. old.Relations.Where(rel => ids.ContainsKey(rel.SourceEntityId) && ids.ContainsKey(rel.TargetEntityId))
                .Select(rel => rel with { SourceEntityId = ids[rel.SourceEntityId], TargetEntityId = ids[rel.TargetEntityId] })]);

        using (await r.Get<KnowledgeGraphLocks>().AcquireAsync(s.GraphId, ct))
        {
            var previous = await graph.GetDocumentEntityIdsAsync(workspace, s.GraphId, document.Id, ct);
            await graph.ReplaceDocumentAsync(workspace, s.GraphId, copy, ct);
            await graph.UpsertEntitiesAsync(workspace, s.GraphId, patch, ct);
            await graph.PruneEntitiesAsync(workspace, s.GraphId, previous, ct);
        }
        s.DocumentNodes[document.Id] = documentNodeId;
        s.Copied[document.Id] = version;
    }

    /// <summary>Vectors in batches of 64, each memoized under <paramref name="key"/> (which names the document version).</summary>
    private static async Task<float[][]> EmbedAsync(Run r, string key, IReadOnlyList<string> inputs, CancellationToken ct)
    {
        var s = r.State;
        var vectors = new List<float[]>(inputs.Count);
        GeneratorHolder? holder = null;
        for (var batch = 0; batch * KnowledgeIngestTaskDefinition.EmbeddingBatchSize < inputs.Count; batch++)
        {
            var slice = inputs.Skip(batch * KnowledgeIngestTaskDefinition.EmbeddingBatchSize).Take(KnowledgeIngestTaskDefinition.EmbeddingBatchSize).ToList();
            var packed = await r.Ctx.MemoAsync($"reindex:{key}:{batch}", async c =>
            {
                holder ??= new GeneratorHolder(await r.Get<IModelClientFactory>().GetEmbeddingGeneratorAsync(s.Model, new ModelCallContext(ModelPurpose.Embedding), c));
                var result = await holder.Generator.GenerateAsync(slice, cancellationToken: c);
                var list = result.Select(e => e.Vector.ToArray()).ToArray();
                if (list.Length != slice.Count || list.Any(v => v.Length != s.Dimensions))
                {
                    throw new OtomoException("embedding_dimensions_mismatch",
                        $"The embedding model returned vectors that do not have {s.Dimensions} dimensions; check the knowledge base's embedding settings.");
                }
                return KnowledgeText.PackVectors(list);
            }, ct);
            vectors.AddRange(KnowledgeText.UnpackVectors(packed));
        }
        return [.. vectors];
    }

    private sealed record GeneratorHolder(Microsoft.Extensions.AI.IEmbeddingGenerator<string, Microsoft.Extensions.AI.Embedding<float>> Generator);

    /// <summary>What a document's copy depends on: its ingestion run and whether it finished.</summary>
    private static string CopyVersion(KnowledgeDocument document) => $"{document.IngestTaskId:N}.{document.Status}";
}
