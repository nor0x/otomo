using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Durable;
using Otomo.Knowledge;
using Otomo.Knowledge.Graph;
using Otomo.Providers;
using Otomo.Server.Endpoints;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.KnowledgeEndpointTests;
using static Otomo.Server.Tests.KnowledgeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 11 §6.4 (KN-09): reindexing into a new graph with a new embedding model, then swapping.</summary>
public sealed class KnowledgeReindexTests
{
    private const int NewDimensions = 32;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<KnowledgeSearchResult> SearchAsync(HttpClient client, Guid kbId, string query, string mode = "auto")
    {
        var response = await client.PostAsJsonAsync($"/api/knowledge-bases/{kbId}/search", new { query, mode }, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<KnowledgeSearchResult>(OtomoJson.Options, Ct))!;
    }

    private static async Task<KnowledgeBase> WaitForReindexAsync(OtomoAppFactory app, Guid kbId)
    {
        KnowledgeBase? kb = null;
        await RuntimeTestApp.WaitUntilAsync(async () =>
        {
            kb = await BaseAsync(app, kbId);
            return kb.ReindexTaskId is null;
        }, "the reindex to finish");
        return kb!;
    }

    /// <summary>The <c>cleanup</c> phase deletes the old graph after the swap.</summary>
    private static Task OldGraphGoneAsync(OtomoAppFactory app, KnowledgeBase old) =>
        RuntimeTestApp.WaitUntilAsync(async () => (await NodesAsync(app, old, KnowledgeLabels.Chunk)).Count == 0, "the old graph to be deleted");

    /// <summary>Switches the base to <c>other-embed</c> (32 dimensions) through the API; the model waits for a reindex.</summary>
    private static async Task PendingModelAsync(HttpClient client, Guid kbId, string etag)
    {
        var response = await PutAsync(client, kbId, new { name = "Handbook", embeddingModel = OtherEmbed, embeddingDimensions = NewDimensions }, etag);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Reindex_moves_chunks_and_entities_to_a_new_graph_with_the_new_model_and_deletes_the_old_one()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = KnowledgeGraphTests.ExtractFromPassage;
        var other = models.EmbeddingModels[OtherEmbed.ModelId] = new WordEmbeddingGenerator(NewDimensions);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        using var __ = client;
        var kb = await CreateBaseAsync(app, graph: true);
        var file = await UploadAsync(app, "harbor.md", "text/markdown");
        var doc = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, null, Ct));
        await WaitForDocumentAsync(app, doc.Id, KnowledgeDocumentStatus.Ready);
        var oldChunks = await NodesAsync(app, kb, KnowledgeLabels.Chunk, doc.Id);
        var oldEntities = (await NodesAsync(app, kb, KnowledgeLabels.Entity)).Select(n => n.Data.GetProperty("name").GetString()).Order().ToList();
        var get = await client.GetAsync($"/api/knowledge-bases/{kb.Id}", Ct);
        await PendingModelAsync(client, kb.Id, get.Headers.ETag!.Tag);
        var extractionCalls = models.For(RuntimeTestApp.ModelId).Requests.Count;

        (await client.PostAsync($"/api/knowledge-bases/{kb.Id}/reindex", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var done = await WaitForReindexAsync(app, kb.Id);

        done.Status.ShouldBe(KnowledgeBaseStatus.Ready);
        done.GraphId.ShouldNotBe(kb.GraphId);
        done.EmbeddingModel.ShouldBe(OtherEmbed);
        done.EmbeddingDimensions.ShouldBe(NewDimensions);
        done.PendingEmbeddingModel.ShouldBeNull();
        done.PendingGraphId.ShouldBeNull();
        other.Inputs.ShouldBe(oldChunks.Count + oldEntities.Count, "every chunk and entity is embedded once with the new model");
        models.For(RuntimeTestApp.ModelId).Requests.Count.ShouldBe(extractionCalls, "the graph is copied, not extracted again");

        var newChunks = await NodesAsync(app, done, KnowledgeLabels.Chunk, doc.Id);
        newChunks.Select(n => n.Data.GetProperty("text").GetString()).ShouldBe(oldChunks.Select(n => n.Data.GetProperty("text").GetString()), ignoreOrder: true);
        (await NodesAsync(app, done, KnowledgeLabels.Entity)).Select(n => n.Data.GetProperty("name").GetString()).Order().ShouldBe(oldEntities);
        await OldGraphGoneAsync(app, kb);
        (await DocumentAsync(app, doc.Id)).GraphNodeId.ShouldBe((await NodesAsync(app, done, KnowledgeLabels.Document, doc.Id)).Single().Id, "the document points at its node in the new graph");

        var result = await SearchAsync(client, kb.Id, "Who founded the Harbor Society?");
        result.Hits.ShouldNotBeEmpty();
        result.Hits[0].DocumentId.ShouldBe(doc.Id);
        result.Entities.ShouldContain(e => e.Name == "Harbor Society", "entities are searched with the new model's vectors");
        var entity = (await client.GetFromJsonAsync<KnowledgeGraphDto>($"/api/knowledge-bases/{kb.Id}/graph?entity=ada&depth=1", OtomoJson.Options, Ct))!;
        entity.Edges.Select(e => e.Type).ShouldBe(["FOUNDED", "PROGRAMMED"], ignoreOrder: true);
    }

    [Fact]
    public async Task Search_and_ingestion_keep_working_during_a_reindex_and_late_documents_are_not_lost()
    {
        var models = new ScriptedModels();
        var other = models.EmbeddingModels[OtherEmbed.ModelId] = new WordEmbeddingGenerator(NewDimensions);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        using var __ = client;
        var (created, etag) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });
        var first = await WithServiceAsync(app, s => s.AddTextAsync(created.Id, "Glaciers", "# Glaciers\n\nGlaciers carve fjords slowly.", KnowledgeSourceKind.Upload, Ct));
        await WaitForDocumentAsync(app, first.Id, KnowledgeDocumentStatus.Ready);
        await PendingModelAsync(client, created.Id, etag);
        var gate = other.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        (await client.PostAsync($"/api/knowledge-bases/{created.Id}/reindex", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var indexing = await BaseAsync(app, created.Id);
        indexing.Status.ShouldBe(KnowledgeBaseStatus.Indexing);
        await (await client.PostAsync($"/api/knowledge-bases/{created.Id}/reindex", null, Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "reindex_running");
        var put = await PutAsync(client, created.Id, new { name = "Handbook", embeddingModel = Embed }, (await client.GetAsync($"/api/knowledge-bases/{created.Id}", Ct)).Headers.ETag!.Tag);
        await put.ShouldBeProblemAsync(HttpStatusCode.Conflict, "reindex_running");

        (await SearchAsync(client, created.Id, "How do glaciers carve fjords?")).Hits[0].DocumentId.ShouldBe(first.Id, "search uses the old graph meanwhile");
        var late = await WithServiceAsync(app, s => s.AddTextAsync(created.Id, "Keeper", "# Keeper\n\nThe lighthouse keeper is Mara Holt.", KnowledgeSourceKind.Upload, Ct));
        await WaitForDocumentAsync(app, late.Id, KnowledgeDocumentStatus.Ready);
        (await SearchAsync(client, created.Id, "Mara Holt lighthouse keeper", "keyword")).Hits[0].DocumentId.ShouldBe(late.Id);

        gate.SetResult();
        var done = await WaitForReindexAsync(app, created.Id);
        done.Status.ShouldBe(KnowledgeBaseStatus.Ready);
        done.GraphId.ShouldNotBe(indexing.GraphId);
        (await NodesAsync(app, done, KnowledgeLabels.Chunk, late.Id)).ShouldNotBeEmpty("a document ingested during the reindex is copied at the swap");
        (await SearchAsync(client, created.Id, "Who is the lighthouse keeper?")).Hits[0].DocumentId.ShouldBe(late.Id);
        (await SearchAsync(client, created.Id, "How do glaciers carve fjords?")).Hits[0].DocumentId.ShouldBe(first.Id);
        await OldGraphGoneAsync(app, indexing);
    }

    [Fact]
    public async Task A_failing_reindex_keeps_the_old_graph_and_can_be_retried()
    {
        var models = new ScriptedModels();
        var other = models.EmbeddingModels[OtherEmbed.ModelId] = new WordEmbeddingGenerator(NewDimensions);
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        using var __ = client;
        var (created, etag) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });
        var doc = await WithServiceAsync(app, s => s.AddTextAsync(created.Id, "Glaciers", "# Glaciers\n\nGlaciers carve fjords slowly.", KnowledgeSourceKind.Upload, Ct));
        await WaitForDocumentAsync(app, doc.Id, KnowledgeDocumentStatus.Ready);
        var original = await BaseAsync(app, created.Id);
        await PendingModelAsync(client, created.Id, etag);
        other.FailNext = new ModelCallException(ModelCallErrorKind.AuthFailed, "bad key");

        (await client.PostAsync($"/api/knowledge-bases/{created.Id}/reindex", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var failed = await WaitForReindexAsync(app, created.Id);

        failed.Status.ShouldBe(KnowledgeBaseStatus.Error);
        failed.GraphId.ShouldBe(original.GraphId);
        failed.EmbeddingModel.ShouldBe(Embed);
        failed.PendingEmbeddingModel.ShouldBe(OtherEmbed, "the pending model stays for a retry");
        var partial = failed.PendingGraphId.ShouldNotBeNull();
        (await SearchAsync(client, created.Id, "How do glaciers carve fjords?")).Hits[0].DocumentId.ShouldBe(doc.Id);

        (await client.PostAsync($"/api/knowledge-bases/{created.Id}/reindex", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var done = await WaitForReindexAsync(app, created.Id);
        done.Status.ShouldBe(KnowledgeBaseStatus.Ready);
        done.EmbeddingModel.ShouldBe(OtherEmbed);
        done.GraphId.ShouldNotBe(partial, "the retry starts a fresh graph");
        var store = app.Services.GetRequiredService<IKnowledgeGraphStore>();
        (await store.ListNodesAsync(WellKnownIds.DefaultWorkspace, partial, KnowledgeLabels.Chunk, null, Ct).ToListAsync(Ct)).ShouldBeEmpty("the failed attempt's graph is deleted");
        (await SearchAsync(client, created.Id, "How do glaciers carve fjords?")).Hits[0].DocumentId.ShouldBe(doc.Id);
    }

    /// <summary>Crashes once, right after the first reindex embedding memo is committed.</summary>
    private sealed class CrashAfterFirstReindexBatch : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) =>
            batch.Ops.Any(o => o is SetMemoOp m && m.Key.StartsWith("reindex:", StringComparison.Ordinal)) && Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new DurableCrashException("killed while reindexing")
                : default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
    }

    [Fact]
    public async Task A_crash_during_a_reindex_resumes_without_embedding_anything_twice()
    {
        var models = new ScriptedModels();
        var other = models.EmbeddingModels[OtherEmbed.ModelId] = new WordEmbeddingGenerator(NewDimensions);
        var faults = new CrashAfterFirstReindexBatch();
        var (first, client) = await StartAsync(models, services: services => services.AddSingleton<IDurableFaultInjector>(faults));
        await using var _ = first;
        using var __ = client;
        var (created, etag) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });
        var docs = new List<KnowledgeDocument>();
        foreach (var (title, text) in new[] { ("Glaciers", "Glaciers carve fjords slowly."), ("Keeper", "The lighthouse keeper is Mara Holt.") })
        {
            var added = await WithServiceAsync(first, s => s.AddTextAsync(created.Id, title, $"# {title}\n\n{text}", KnowledgeSourceKind.Upload, Ct));
            docs.Add(await WaitForDocumentAsync(first, added.Id, KnowledgeDocumentStatus.Ready));
        }
        var original = await BaseAsync(first, created.Id);
        await PendingModelAsync(client, created.Id, etag);

        (await client.PostAsync($"/api/knowledge-bases/{created.Id}/reindex", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");
        other.Calls.ShouldBe(1);

        await using var second = RuntimeTestApp.Create(models, settings: new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        var done = await WaitForReindexAsync(second, created.Id);

        done.Status.ShouldBe(KnowledgeBaseStatus.Ready);
        done.EmbeddingModel.ShouldBe(OtherEmbed);
        other.Inputs.ShouldBe(docs.Sum(d => d.ChunkCount), "every chunk is embedded once with the new model");
        foreach (var doc in docs)
        {
            (await NodesAsync(second, done, KnowledgeLabels.Chunk, doc.Id)).Count.ShouldBe(doc.ChunkCount);
        }
        await OldGraphGoneAsync(second, original);
    }
}
