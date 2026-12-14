using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Durable;
using Otomo.Knowledge.Extraction;
using Otomo.Knowledge.Graph;
using Otomo.Runtime.Knowledge;
using Otomo.Runtime.Tools.Builtin;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.KnowledgeTestApp;

namespace Otomo.Server.Tests;

/// <summary>KN-04: the ingestion task (extract, chunk, embed, write, finalize) with status projection, events and memoized embeddings.</summary>
public sealed class KnowledgeIngestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Sentences(int count) => string.Join(" ", Enumerable.Range(0, count).Select(i =>
        $"Fact number {i} says the lighthouse keeper polished lens part {i % 13} before the storm number {i % 7} arrived."));

    [Fact]
    public async Task A_text_document_is_chunked_embedded_and_written_to_the_graph()
    {
        var models = new ScriptedModels();
        var (app, events) = Create(models);
        await using var _ = app;
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app, chunking: new ChunkingSettings(60, 10));
        var markdown = "# Lighthouse notes\n\n" + Sentences(30);

        var added = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "Lighthouse notes", markdown, KnowledgeSourceKind.Upload, Ct));
        var document = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Ready);

        document.ChunkCount.ShouldBeGreaterThan(5);
        document.IndexedAt.ShouldNotBeNull();
        document.GraphNodeId.ShouldNotBeNull();
        document.Title.ShouldBe("Lighthouse notes");
        var chunks = await NodesAsync(app, kb, KnowledgeLabels.Chunk, document.Id);
        chunks.Count.ShouldBe(document.ChunkCount);
        chunks.Select(c => c.Data.GetProperty("headings")[0].GetString()).Distinct().ShouldBe(["Lighthouse notes"]);
        (await NodesAsync(app, kb, KnowledgeLabels.Document, document.Id)).Single().Id.ShouldBe(document.GraphNodeId!.Value);
        var updated = await BaseAsync(app, kb.Id);
        updated.DocumentCount.ShouldBe(1);
        updated.ChunkCount.ShouldBe(document.ChunkCount);
        updated.ConcurrencyStamp.ShouldBe(kb.ConcurrencyStamp, "counters do not change the base's ETag");
        models.Embeddings.Inputs.ShouldBe(document.ChunkCount);
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(StatusEvents(events, kb.Id, document.Id).Count == 5), "the events");
        StatusEvents(events, kb.Id, document.Id).ShouldBe([
            KnowledgeDocumentStatus.Pending, KnowledgeDocumentStatus.Extracting, KnowledgeDocumentStatus.Chunking,
            KnowledgeDocumentStatus.Embedding, KnowledgeDocumentStatus.Ready]);
    }

    [Fact]
    public async Task An_uploaded_pdf_gets_its_title_and_pages_from_extraction()
    {
        Assert.SkipUnless(XbergPlatform.IsAvailable, "xberg does not load here.");
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);
        var file = await UploadAsync(app, "otters.pdf", "application/pdf");

        var added = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, null, Ct));
        added.Title.ShouldBe("otters");
        var document = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Ready);

        document.Title.ShouldBe("Otter Field Guide");
        var chunks = await NodesAsync(app, kb, KnowledgeLabels.Chunk, document.Id);
        chunks.Select(c => c.Data.GetProperty("page").GetInt32()).Order().ShouldBe([1, 2]);
        chunks.ShouldContain(c => c.Data.GetProperty("text").GetString()!.Contains("Kelp forests", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_content_twice_returns_the_existing_document()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);

        var first = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "Notes", "Same words.", KnowledgeSourceKind.Upload, Ct));
        var second = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "Other title", "Same words.", KnowledgeSourceKind.AgentWritten, Ct));
        var file = await UploadAsync(app, "glaciers.md", "text/markdown");
        var third = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, null, Ct));
        var fourth = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, "Again", Ct));

        second.Id.ShouldBe(first.Id);
        fourth.Id.ShouldBe(third.Id);
        (await BaseAsync(app, kb.Id)).DocumentCount.ShouldBe(2);
        await WaitForDocumentAsync(app, third.Id, KnowledgeDocumentStatus.Ready);
        (await DocumentAsync(app, third.Id)).Title.ShouldBe("Glacier Primer");
    }

    [Fact]
    public async Task A_document_that_cannot_be_extracted_fails_with_its_error_and_can_be_reingested()
    {
        Assert.SkipUnless(XbergPlatform.IsAvailable, "xberg does not load here.");
        var models = new ScriptedModels();
        var (app, events) = Create(models);
        await using var _ = app;
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);
        var file = await UploadAsync(app, "broken.pdf", "%PDF-1.7 not really a pdf"u8.ToArray(), "application/pdf");

        var added = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, "Broken", Ct));
        var failed = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Failed);

        failed.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(StatusEvents(events, kb.Id, added.Id).Count == 3), "the events");
        StatusEvents(events, kb.Id, added.Id).ShouldBe([KnowledgeDocumentStatus.Pending, KnowledgeDocumentStatus.Extracting, KnowledgeDocumentStatus.Failed]);
        var task = await app.Services.GetRequiredService<DurableHarness>().GetTaskAsync(failed.IngestTaskId!.Value, Ct);
        task!.Status.ShouldBe(DurableTaskStatus.Failed);
        task.Error!.Code.ShouldBe("extraction_failed");

        var again = await WithServiceAsync(app, s => s.ReingestAsync(kb.Id, added.Id, Ct));
        again.IngestTaskId.ShouldNotBe(failed.IngestTaskId);
        (await WaitForDocumentAsync(app, added.Id)).Status.ShouldBe(KnowledgeDocumentStatus.Failed);
        models.Embeddings.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_non_transient_embedding_error_fails_the_document()
    {
        var models = new ScriptedModels();
        await using var app = RuntimeTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);
        models.Embeddings.FailNext = new Otomo.Providers.ModelCallException(Otomo.Providers.ModelCallErrorKind.AuthFailed, "bad key");

        var added = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "Notes", "Some words to embed.", KnowledgeSourceKind.Upload, Ct));
        var failed = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Failed);

        failed.ErrorMessage.ShouldBe("The embedding model failed: bad key");
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://127.0.0.1:5280/api/meta")]
    [InlineData("http://10.0.0.8/")]
    [InlineData("http://[::1]/")]
    public async Task Add_url_refuses_private_loopback_and_metadata_addresses(string url)
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);

        var added = await WithServiceAsync(app, s => s.AddUrlAsync(kb.Id, url, Ct));
        var failed = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Failed);

        failed.ErrorMessage!.ShouldContain("private or local address");
        failed.FileId.ShouldBe(Guid.Empty);
    }

    [Fact]
    public async Task Add_url_refuses_a_host_that_rebinds_to_a_private_address()
    {
        await using var app = RuntimeTestApp.Create(new ScriptedModels());
        app.ExtraServices += services => services.AddSingleton<IHostResolver>(new FixedResolver("docs.example.test", "93.184.216.34", "192.168.1.20"));
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);

        var added = await WithServiceAsync(app, s => s.AddUrlAsync(kb.Id, "https://docs.example.test/guide", Ct));
        var failed = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Failed);

        var task = await app.Services.GetRequiredService<DurableHarness>().GetTaskAsync(failed.IngestTaskId!.Value, Ct);
        failed.ErrorMessage!.ShouldContain("192.168.1.20");
        task!.Error!.Code.ShouldBe("blocked_destination");
        (await Should.ThrowAsync<OtomoException>(() => WithServiceAsync(app, s => s.AddUrlAsync(kb.Id, "file:///etc/passwd", Ct))))
            .ErrorCode.ShouldBe("invalid_url");
    }

    [Fact]
    public async Task Add_url_fetches_converts_and_indexes_a_page()
    {
        Assert.SkipUnless(XbergPlatform.IsAvailable, "xberg does not load here.");
        await using var server = await MockHttpServer.StartAsync(Ct);
        server.Handlers["/tidepools"] = async http =>
        {
            http.Response.ContentType = "text/html; charset=utf-8";
            await http.Response.SendFileAsync(Fixture("tidepools.html"), Ct);
        };
        // Only with AllowPrivateNetworks (trusted networks and tests) can a local server be reached.
        await using var app = RuntimeTestApp.Create(new ScriptedModels(), settings: new() { ["Otomo:Runtime:WebFetch:AllowPrivateNetworks"] = "true" });
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app);

        var added = await WithServiceAsync(app, s => s.AddUrlAsync(kb.Id, server.Url("/tidepools"), Ct));
        var document = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Ready);

        document.Title.ShouldBe("Tide Pool Notes");
        document.FileId.ShouldNotBe(Guid.Empty);
        document.SourceUri.ShouldBe(server.Url("/tidepools"));
        var chunks = await NodesAsync(app, kb, KnowledgeLabels.Chunk, document.Id);
        chunks.ShouldContain(c => c.Data.GetProperty("text").GetString()!.Contains("| Anemone  | Plankton |", StringComparison.Ordinal));
        var again = await WithServiceAsync(app, s => s.AddUrlAsync(kb.Id, server.Url("/tidepools"), Ct));
        again.Id.ShouldBe(document.Id);
    }

    /// <summary>Crashes once, right after the memo of embedding batch 1 is committed.</summary>
    private sealed class CrashAfterSecondEmbeddingBatch : IDurableFaultInjector
    {
        private int _fired;

        public bool Fired => Volatile.Read(ref _fired) == 1;

        public ValueTask BeforeCommitAsync(CommitBatch batch, CancellationToken ct) => default;

        public ValueTask AfterCommitAsync(CommitBatch batch, CancellationToken ct) =>
            batch.Ops.Any(o => o is SetMemoOp m && m.Key.StartsWith("embed:1:", StringComparison.Ordinal)) && Interlocked.Exchange(ref _fired, 1) == 0
                ? throw new DurableCrashException("killed while embedding")
                : default;

        public ValueTask MidPhaseAsync(Guid taskId, string phase, CancellationToken ct) => default;
    }

    [Fact]
    public async Task A_crash_during_embed_does_not_re_embed_completed_batches()
    {
        var models = new ScriptedModels();
        var faults = new CrashAfterSecondEmbeddingBatch();
        await using var first = RuntimeTestApp.Create(models);
        first.ExtraServices += services => services.AddSingleton<IDurableFaultInjector>(faults);
        using var client = await first.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(first, chunking: new ChunkingSettings(40, 0));
        var markdown = Sentences(400);

        var added = await WithServiceAsync(first, s => s.AddTextAsync(kb.Id, "Big notes", markdown, KnowledgeSourceKind.Upload, Ct));
        await RuntimeTestApp.WaitUntilAsync(() => Task.FromResult(faults.Fired), "the simulated crash");
        models.Embeddings.Calls.ShouldBe(2);
        var inputsBeforeCrash = models.Embeddings.Inputs;
        inputsBeforeCrash.ShouldBe(2 * KnowledgeIngestTaskDefinition.EmbeddingBatchSize);

        // Another server process on the same data folder; its clock is past the dead process's lease.
        await using var second = RuntimeTestApp.Create(models, settings: new() { ["Otomo:DataDir"] = first.DataDir });
        second.Clock.Advance(TimeSpan.FromMinutes(15));
        using var client2 = second.CreateWebClient();
        var document = await WaitForDocumentAsync(second, added.Id, KnowledgeDocumentStatus.Ready);

        var batches = (document.ChunkCount + KnowledgeIngestTaskDefinition.EmbeddingBatchSize - 1) / KnowledgeIngestTaskDefinition.EmbeddingBatchSize;
        batches.ShouldBeGreaterThan(2);
        models.Embeddings.Calls.ShouldBe(batches, "every batch is embedded exactly once");
        models.Embeddings.Inputs.ShouldBe(document.ChunkCount);
        (await NodesAsync(second, kb, KnowledgeLabels.Chunk, document.Id)).Count.ShouldBe(document.ChunkCount);
    }

    /// <summary>Resolves one name to a fixed answer (a public and a private address: DNS rebinding).</summary>
    private sealed class FixedResolver(string host, params string[] addresses) : IHostResolver
    {
        public Task<IPAddress[]> ResolveAsync(string name, CancellationToken ct) =>
            Task.FromResult(IPAddress.TryParse(name, out var ip) ? [ip]
                : string.Equals(name, host, StringComparison.OrdinalIgnoreCase) ? addresses.Select(IPAddress.Parse).ToArray() : []);
    }
}
