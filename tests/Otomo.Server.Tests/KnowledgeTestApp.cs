using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Knowledge.Graph;
using Otomo.Runtime.Knowledge;
using Otomo.Server.Knowledge;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Server.Tests;

/// <summary>Helpers for knowledge tests (spec 11): bases on the scripted embedding model, document waits, graph reads.</summary>
internal static class KnowledgeTestApp
{
    public const string EmbeddingModelId = "test-embed";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Fixture(string name) => Path.Combine(RepoPaths.Root, "tests", "fixtures", "knowledge", name);

    /// <summary>A knowledge base on <see cref="ScriptedModels.Embeddings"/>.</summary>
    public static async Task<KnowledgeBase> CreateBaseAsync(OtomoAppFactory app, string name = "Test KB", ChunkingSettings? chunking = null, bool graph = false)
    {
        await RuntimeTestApp.AddConnectionAsync(app);
        await using var db = app.CreateDbContext();
        var kb = new KnowledgeBase
        {
            Name = name,
            GraphId = Guid.CreateVersion7(),
            EmbeddingModel = new ModelRef(RuntimeTestApp.ConnectionId, EmbeddingModelId),
            EmbeddingDimensions = WordEmbeddingGenerator.DefaultDimensions,
            Chunking = chunking ?? new ChunkingSettings(),
            GraphExtraction = new GraphExtractionSettings { Enabled = graph, Model = graph ? new ModelRef(RuntimeTestApp.ConnectionId, RuntimeTestApp.ModelId) : null },
        };
        db.KnowledgeBases.Add(kb);
        await db.SaveChangesAsync(Ct);
        return kb;
    }

    public static async Task<T> WithServiceAsync<T>(OtomoAppFactory app, Func<KnowledgeService, Task<T>> action)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<KnowledgeService>());
    }

    public static async Task<FileObject> UploadAsync(OtomoAppFactory app, string fixture, string mimeType) =>
        await UploadAsync(app, fixture, await File.ReadAllBytesAsync(Fixture(fixture), Ct), mimeType);

    public static async Task<FileObject> UploadAsync(OtomoAppFactory app, string fileName, byte[] content, string mimeType)
    {
        await using var scope = app.Services.CreateAsyncScope();
        using var stream = new MemoryStream(content);
        return await scope.ServiceProvider.GetRequiredService<IFileService>().CreateAsync(stream, fileName, mimeType, FileOrigin.ChatUpload, Ct);
    }

    public static async Task<KnowledgeDocument> DocumentAsync(OtomoAppFactory app, Guid documentId)
    {
        await using var db = app.CreateDbContext();
        return await db.KnowledgeDocuments.AsNoTracking().SingleAsync(d => d.Id == documentId, Ct);
    }

    public static async Task<KnowledgeBase> BaseAsync(OtomoAppFactory app, Guid id)
    {
        await using var db = app.CreateDbContext();
        return await db.KnowledgeBases.AsNoTracking().SingleAsync(k => k.Id == id, Ct);
    }

    /// <summary>Waits until the document is <c>Ready</c> or <c>Failed</c>.</summary>
    public static async Task<KnowledgeDocument> WaitForDocumentAsync(OtomoAppFactory app, Guid documentId, KnowledgeDocumentStatus? expected = null)
    {
        KnowledgeDocument? document = null;
        try
        {
            await RuntimeTestApp.WaitUntilAsync(async () =>
            {
                document = await DocumentAsync(app, documentId);
                return document.Status is KnowledgeDocumentStatus.Ready or KnowledgeDocumentStatus.Failed;
            }, $"document {documentId} to finish ingesting");
        }
        catch (TimeoutException ex)
        {
            // Where it stopped: the document's status and the ingestion task's phase.
            var task = document?.IngestTaskId is { } taskId ? await app.Services.GetRequiredService<DurableHarness>().GetTaskAsync(taskId, Ct) : null;
            throw new TimeoutException($"{ex.Message}; the document is {document?.Status}, its task {task?.Status.ToString() ?? "missing"} in phase {task?.Phase} (wakes at {task?.WakeAt:O}, error: {task?.Error?.Message})", ex);
        }
        if (expected is { } status)
        {
            document!.Status.ShouldBe(status, document.ErrorMessage);
        }
        return document!;
    }

    public static async Task<List<GraphNode>> NodesAsync(OtomoAppFactory app, KnowledgeBase kb, string label, Guid? documentId = null)
    {
        var store = app.Services.GetRequiredService<IKnowledgeGraphStore>();
        return await store.ListNodesAsync(WellKnownIds.DefaultWorkspace, kb.GraphId, label, documentId, Ct).ToListAsync(Ct);
    }

    /// <summary>An app on <paramref name="models"/> that records the durable events it commits.</summary>
    public static (OtomoAppFactory App, EventRecorder Events) Create(ScriptedModels models, Dictionary<string, string?>? settings = null)
    {
        var events = new EventRecorder();
        var app = RuntimeTestApp.Create(models, settings: settings);
        app.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(events);
        return (app, events);
    }

    /// <summary>The <c>knowledge.document</c> statuses committed for a document, in order.</summary>
    public static List<KnowledgeDocumentStatus> StatusEvents(EventRecorder events, Guid knowledgeBaseId, Guid documentId) =>
        [.. events.Snapshot()
            .Where(e => e.Topic == KnowledgeEvents.Topic(knowledgeBaseId) && e.Type == KnowledgeEvents.Document)
            .Where(e => e.Data["documentId"]!.GetValue<Guid>() == documentId)
            .Select(e => Enum.Parse<KnowledgeDocumentStatus>(e.Data["status"]!.GetValue<string>(), ignoreCase: true))];
}

/// <summary>Records the events of every successful durable commit (outbox rows, before they are published).</summary>
internal sealed class EventRecorder : IDurableFaultInjector
{
    private readonly List<EmitOp> _events = [];

    public List<EmitOp> Snapshot()
    {
        lock (_events)
        {
            return [.. _events];
        }
    }

    public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

    public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct)
    {
        lock (_events)
        {
            _events.AddRange(batch.Ops.OfType<EmitOp>().Where(e => e.Bind is null));
        }
        return default;
    }

    public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
}
