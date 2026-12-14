using System.Net;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Core;
using Otomo.Core.Agents;
using Otomo.Core.Entities;
using Otomo.Knowledge;
using Otomo.Knowledge.Extraction;
using Otomo.Knowledge.Graph;
using Otomo.Server.Api;
using Otomo.Server.Endpoints;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.KnowledgeTestApp;

namespace Otomo.Server.Tests;

/// <summary>Spec 11: the knowledge feature flag and the knowledge endpoints.</summary>
public sealed class KnowledgeEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An extractor on a platform xberg does not ship for.</summary>
    private sealed class UnavailableExtractor : IDocumentExtractor
    {
        public bool IsAvailable => false;

        public Task<ExtractedContent> ExtractAsync(ReadOnlyMemory<byte> content, ExtractionRequest request, CancellationToken ct) =>
            throw OtomoException.Unavailable("extraction_unavailable", "Not here.");
    }

    [Fact]
    public async Task Meta_reports_knowledge_unavailable_where_xberg_does_not_load()
    {
        await using var app = new OtomoAppFactory();
        app.ExtraServices = services =>
        {
            services.RemoveAll<IDocumentExtractor>();
            services.AddSingleton<IDocumentExtractor, UnavailableExtractor>();
        };
        using var client = app.CreateWebClient();

        var meta = await client.GetFromJsonAsync<MetaDto>("/api/meta", OtomoJson.Options, Ct);

        meta!.Features.Knowledge.ShouldBe("unavailable");
    }

    [Fact]
    public async Task Meta_reports_knowledge_available_where_xberg_loads()
    {
        Assert.SkipUnless(XbergPlatform.IsAvailable, "xberg does not load here.");
        await using var app = new OtomoAppFactory();
        using var client = app.CreateWebClient();

        var meta = await client.GetFromJsonAsync<MetaDto>("/api/meta", OtomoJson.Options, Ct);

        meta!.Features.Knowledge.ShouldBe("available");
    }

    // ---- KN-08: endpoints ------------------------------------------------------------------------------------------

    internal static readonly ModelRef Embed = new(RuntimeTestApp.ConnectionId, EmbeddingModelId);
    internal static readonly ModelRef OtherEmbed = new(RuntimeTestApp.ConnectionId, "other-embed");

    internal static async Task<(OtomoAppFactory App, HttpClient Client)> StartAsync(
        ScriptedModels? models = null, Dictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null)
    {
        var app = RuntimeTestApp.Create(models ?? new ScriptedModels(), settings: settings);
        if (services is not null)
        {
            app.ExtraServices += services;
        }
        var client = await app.AuthenticatedClientAsync();
        await RuntimeTestApp.AddConnectionAsync(app);
        await using var db = app.CreateDbContext();
        foreach (var id in new[] { EmbeddingModelId, OtherEmbed.ModelId })
        {
            db.ModelInfos.Add(new ModelInfo { ConnectionId = RuntimeTestApp.ConnectionId, ModelId = id, DisplayName = id, IsEmbedding = true, Source = ModelInfoSource.Manual });
        }
        await db.SaveChangesAsync(Ct);
        return (app, client);
    }

    internal static async Task<(KnowledgeBaseDto Base, string ETag)> CreateViaApiAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync("/api/knowledge-bases", body, OtomoJson.Options, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return ((await response.Content.ReadFromJsonAsync<KnowledgeBaseDto>(OtomoJson.Options, Ct))!, response.Headers.ETag!.Tag);
    }

    internal static Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, object body, string? etag)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/knowledge-bases/{id}") { Content = JsonContent.Create(body, options: OtomoJson.Options) };
        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        }
        return client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Bases_are_created_read_and_updated_with_etags_and_validation()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;

        var (kb, etag) = await CreateViaApiAsync(client, new { name = "Handbook", description = "Staff rules", embeddingModel = Embed });
        kb.EmbeddingDimensions.ShouldBe(WordEmbeddingGenerator.DefaultDimensions, "unknown dimensions are probed");
        kb.Status.ShouldBe(KnowledgeBaseStatus.Ready);
        kb.Chunking.ShouldBe(new ChunkingSettings());
        kb.GraphExtraction.Enabled.ShouldBeFalse();

        var get = await client.GetAsync($"/api/knowledge-bases/{kb.Id}", Ct);
        get.Headers.ETag!.Tag.ShouldBe(etag);
        (await client.GetFromJsonAsync<List<KnowledgeBaseDto>>("/api/knowledge-bases", OtomoJson.Options, Ct))!.Single().Name.ShouldBe("Handbook");

        var update = new { name = "Staff handbook", description = "", embeddingModel = Embed, chunking = new ChunkingSettings(400, 50), graphExtraction = new { enabled = true, entityTypes = new[] { "Person", " person ", "Place" } } };
        await (await PutAsync(client, kb.Id, update, null)).ShouldBeProblemAsync(HttpStatusCode.PreconditionRequired, "if_match_required");
        await (await PutAsync(client, kb.Id, update, "\"999\"")).ShouldBeProblemAsync(HttpStatusCode.PreconditionFailed, "concurrency_conflict");
        var ok = await PutAsync(client, kb.Id, update, etag);
        ok.StatusCode.ShouldBe(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync(Ct));
        ok.Headers.ETag!.Tag.ShouldNotBe(etag);
        var updated = (await ok.Content.ReadFromJsonAsync<KnowledgeBaseDto>(OtomoJson.Options, Ct))!;
        updated.Name.ShouldBe("Staff handbook");
        updated.Chunking.TargetTokens.ShouldBe(400);
        updated.GraphExtraction.EntityTypes.ShouldBe(["Person", "Place"]);
        updated.Status.ShouldBe(KnowledgeBaseStatus.Ready);

        await (await client.PostAsJsonAsync("/api/knowledge-bases", new { name = "X", embeddingModel = new ModelRef(RuntimeTestApp.ConnectionId, RuntimeTestApp.ModelId) }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "not_an_embedding_model");
        await (await client.PostAsJsonAsync("/api/knowledge-bases", new { name = "X" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "embedding_model_required");
        await (await client.PostAsJsonAsync("/api/knowledge-bases", new { name = "X", embeddingModel = Embed, chunking = new ChunkingSettings(50, 0) }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_chunking");
        (await client.PostAsJsonAsync("/api/knowledge-bases", new { name = "" }, OtomoJson.Options, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await (await client.GetAsync($"/api/knowledge-bases/{Guid.CreateVersion7()}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "knowledge_base_not_found");
    }

    [Fact]
    public async Task A_new_embedding_model_waits_for_a_reindex_and_switching_back_clears_it()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var (kb, etag) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });

        var changed = await PutAsync(client, kb.Id, new { name = "Handbook", embeddingModel = OtherEmbed, embeddingDimensions = 32 }, etag);
        var pending = (await changed.Content.ReadFromJsonAsync<KnowledgeBaseDto>(OtomoJson.Options, Ct))!;
        pending.Status.ShouldBe(KnowledgeBaseStatus.NeedsReindex);
        pending.EmbeddingModel.ShouldBe(Embed, "the graph keeps its model until the reindex");
        pending.PendingEmbeddingModel.ShouldBe(OtherEmbed);
        pending.PendingEmbeddingDimensions.ShouldBe(32);

        var back = await PutAsync(client, kb.Id, new { name = "Handbook", embeddingModel = Embed }, changed.Headers.ETag!.Tag);
        var ready = (await back.Content.ReadFromJsonAsync<KnowledgeBaseDto>(OtomoJson.Options, Ct))!;
        ready.Status.ShouldBe(KnowledgeBaseStatus.Ready);
        ready.PendingEmbeddingModel.ShouldBeNull();
        ready.PendingEmbeddingDimensions.ShouldBeNull();
    }

    [Fact]
    public async Task Documents_are_uploaded_listed_inspected_searched_and_deleted()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var (kb, _) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });
        var root = $"/api/knowledge-bases/{kb.Id}";

        using var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(await File.ReadAllBytesAsync(Fixture("glaciers.md"), Ct)) { Headers = { ContentType = new MediaTypeHeaderValue("text/markdown") } }, "files", "glaciers.md" },
            { new ByteArrayContent(await File.ReadAllBytesAsync(Fixture("tidepools.html"), Ct)) { Headers = { ContentType = new MediaTypeHeaderValue("text/html") } }, "files", "tidepools.html" },
        };
        var upload = await client.PostAsync(root + "/documents", form, Ct);
        upload.StatusCode.ShouldBe(HttpStatusCode.Accepted, await upload.Content.ReadAsStringAsync(Ct));
        var uploaded = (await upload.Content.ReadFromJsonAsync<List<KnowledgeDocumentDto>>(OtomoJson.Options, Ct))!;
        uploaded.Select(d => d.FileName).ShouldBe(["glaciers.md", "tidepools.html"]);
        uploaded.ShouldAllBe(d => d.Status == KnowledgeDocumentStatus.Pending && d.SizeBytes > 0);
        var text = await client.PostAsJsonAsync(root + "/documents/text", new { title = "Keeper", markdown = "# Keeper\n\nThe lighthouse keeper is Mara Holt." }, OtomoJson.Options, Ct);
        text.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var keeper = (await text.Content.ReadFromJsonAsync<KnowledgeDocumentDto>(OtomoJson.Options, Ct))!;
        await (await client.PostAsJsonAsync(root + "/documents/url", new { url = "ftp://example.com/a" }, OtomoJson.Options, Ct))
            .ShouldBeProblemAsync(HttpStatusCode.BadRequest, "invalid_url");
        foreach (var d in uploaded.Append(keeper))
        {
            await WaitForDocumentAsync(app, d.Id, KnowledgeDocumentStatus.Ready);
        }

        var first = (await client.GetFromJsonAsync<CursorPage<KnowledgeDocumentDto>>(root + "/documents?limit=2", OtomoJson.Options, Ct))!;
        first.Items.Select(d => d.Id).ShouldBe([keeper.Id, uploaded[1].Id], "newest first");
        var second = (await client.GetFromJsonAsync<CursorPage<KnowledgeDocumentDto>>(root + $"/documents?limit=2&cursor={first.NextCursor}", OtomoJson.Options, Ct))!;
        second.Items.Single().Id.ShouldBe(uploaded[0].Id);
        second.NextCursor.ShouldBeNull();
        (await client.GetFromJsonAsync<CursorPage<KnowledgeDocumentDto>>(root + "/documents?status=Failed", OtomoJson.Options, Ct))!.Items.ShouldBeEmpty();
        var detail = (await client.GetFromJsonAsync<KnowledgeDocumentDto>(root + $"/documents/{keeper.Id}", OtomoJson.Options, Ct))!;
        detail.ChunkCount.ShouldBe(1);
        detail.IndexedAt.ShouldNotBeNull();
        var chunks = (await client.GetFromJsonAsync<List<KnowledgeChunkDto>>(root + $"/documents/{uploaded[0].Id}/chunks", OtomoJson.Options, Ct))!;
        chunks.Select(c => c.Index).ShouldBe(Enumerable.Range(0, chunks.Count));
        chunks.ShouldAllBe(c => c.TokenCount > 0);

        var search = await client.PostAsJsonAsync(root + "/search", new { query = "Who is the lighthouse keeper?", topK = 3 }, OtomoJson.Options, Ct);
        search.StatusCode.ShouldBe(HttpStatusCode.OK, await search.Content.ReadAsStringAsync(Ct));
        var result = (await search.Content.ReadFromJsonAsync<KnowledgeSearchResult>(OtomoJson.Options, Ct))!;
        result.Hits[0].DocumentId.ShouldBe(keeper.Id);
        (await client.GetFromJsonAsync<KnowledgeBaseDto>(root, OtomoJson.Options, Ct))!.DocumentCount.ShouldBe(3);

        (await client.PostAsync(root + $"/documents/{keeper.Id}/reingest", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Accepted);
        await RuntimeTestApp.WaitUntilAsync(async () => (await DocumentAsync(app, keeper.Id)).Status == KnowledgeDocumentStatus.Ready, "the reingest");
        (await client.DeleteAsync(root + $"/documents/{keeper.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await (await client.GetAsync(root + $"/documents/{keeper.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "document_not_found");
        var after = (await (await client.PostAsJsonAsync(root + "/search", new { query = "Mara Holt lighthouse keeper", mode = "keyword" }, OtomoJson.Options, Ct))
            .Content.ReadFromJsonAsync<KnowledgeSearchResult>(OtomoJson.Options, Ct))!;
        after.Hits.ShouldNotContain(h => h.DocumentId == keeper.Id);
        (await NodesAsync(app, (await BaseAsync(app, kb.Id)), KnowledgeLabels.Chunk, keeper.Id)).ShouldBeEmpty();
        var counted = (await client.GetFromJsonAsync<KnowledgeBaseDto>(root, OtomoJson.Options, Ct))!;
        counted.DocumentCount.ShouldBe(2);
        counted.ChunkCount.ShouldBe(chunks.Count + (await DocumentAsync(app, uploaded[1].Id)).ChunkCount);
    }

    [Fact]
    public async Task Uploads_over_the_size_limit_are_refused()
    {
        var (app, client) = await StartAsync(settings: new() { ["Otomo:Knowledge:MaxDocumentMb"] = "1" });
        await using var _ = app;
        using var __ = client;
        var (kb, _) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });

        using var form = new MultipartFormDataContent { { new ByteArrayContent(new byte[(1024 * 1024) + 1]), "files", "big.txt" } };
        await (await client.PostAsync($"/api/knowledge-bases/{kb.Id}/documents", form, Ct)).ShouldBeProblemAsync(HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        await using var db = app.CreateDbContext();
        (await db.KnowledgeDocuments.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task The_graph_endpoint_serves_entities_relations_and_entity_details()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = KnowledgeGraphTests.ExtractFromPassage;
        var (app, client) = await StartAsync(models);
        await using var _ = app;
        using var __ = client;
        var kb = await CreateBaseAsync(app, graph: true);
        var file = await UploadAsync(app, "harbor.md", "text/markdown");
        var added = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, null, Ct));
        await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Ready);
        var root = $"/api/knowledge-bases/{kb.Id}";

        var top = (await client.GetFromJsonAsync<KnowledgeGraphDto>(root + "/graph?limit=2", OtomoJson.Options, Ct))!;
        top.Nodes.Select(n => n.Name).ShouldBe(["Harbor Society", "Ada Lovelace"], ignoreOrder: true);
        top.Truncated.ShouldBeTrue();
        top.Edges.ShouldContain(e => e.Type == "FOUNDED");

        var around = (await client.GetFromJsonAsync<KnowledgeGraphDto>(root + "/graph?entity=ada&depth=1", OtomoJson.Options, Ct))!;
        around.Nodes.Select(n => n.Name).ShouldBe(["Ada Lovelace", "Harbor Society", "Difference Engine"], ignoreOrder: true);
        around.Edges.Select(e => e.Type).ShouldBe(["FOUNDED", "PROGRAMMED"], ignoreOrder: true);
        (await client.GetFromJsonAsync<KnowledgeGraphDto>(root + "/graph?entity=ada&depth=2", OtomoJson.Options, Ct))!.Nodes.Count.ShouldBe(5);

        var ada = around.Nodes.Single(n => n.Name == "Ada Lovelace");
        var entity = (await client.GetFromJsonAsync<KnowledgeEntityDto>(root + $"/graph/entities/{ada.Id}", OtomoJson.Options, Ct))!;
        entity.Type.ShouldBe("Person");
        entity.MentionCount.ShouldBe(2);
        entity.Relations.ShouldContain(r => r.Type == "FOUNDED" && r.Outgoing && r.EntityName == "Harbor Society");
        entity.Chunks.Count.ShouldBe(2);
        entity.Chunks.ShouldAllBe(c => c.DocumentId == added.Id && c.DocumentTitle == "harbor");
        await (await client.GetAsync(root + $"/graph/entities/{Guid.CreateVersion7()}", Ct)).ShouldBeProblemAsync(HttpStatusCode.NotFound, "entity_not_found");
    }

    [Fact]
    public async Task A_base_in_use_cannot_be_deleted_and_deleting_removes_documents_and_graph()
    {
        var (app, client) = await StartAsync();
        await using var _ = app;
        using var __ = client;
        var (kb, _) = await CreateViaApiAsync(client, new { name = "Handbook", embeddingModel = Embed });
        var doc = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "Keeper", "# Keeper\n\nMara Holt keeps the light.", KnowledgeSourceKind.Upload, Ct));
        await WaitForDocumentAsync(app, doc.Id, KnowledgeDocumentStatus.Ready);
        var agentId = await RuntimeTestApp.CreateAgentAsync(client, new AgentConfig { Knowledge = new KnowledgeSettings { KnowledgeBaseIds = [kb.Id] } }, name: "Keeper bot");
        var graphId = (await BaseAsync(app, kb.Id)).GraphId;
        var store = app.Services.GetRequiredService<IKnowledgeGraphStore>();
        (await store.KeywordSearchAsync(WellKnownIds.DefaultWorkspace, graphId, KnowledgeLabels.Chunk, "Mara", 5, Ct)).ShouldNotBeEmpty();

        var conflict = await (await client.DeleteAsync($"/api/knowledge-bases/{kb.Id}", Ct)).ShouldBeProblemAsync(HttpStatusCode.Conflict, "in_use");
        conflict.Detail!.ShouldContain("Keeper bot");
        (await client.GetFromJsonAsync<KnowledgeBaseDto>($"/api/knowledge-bases/{kb.Id}", OtomoJson.Options, Ct))!.UsedBy.ShouldBe(["Keeper bot"]);

        await using (var db = app.CreateDbContext())
        {
            var agent = await db.Agents.SingleAsync(a => a.Id == agentId, Ct);
            var version = await db.AgentVersions.SingleAsync(v => v.Id == agent.CurrentVersionId, Ct);
            version.Config = version.Config with { Knowledge = new KnowledgeSettings() };
            await db.SaveChangesAsync(Ct);
        }
        (await client.DeleteAsync($"/api/knowledge-bases/{kb.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await using var check = app.CreateDbContext();
        (await check.KnowledgeDocuments.CountAsync(Ct)).ShouldBe(0);
        (await store.KeywordSearchAsync(WellKnownIds.DefaultWorkspace, graphId, KnowledgeLabels.Chunk, "Mara", 5, Ct)).ShouldBeEmpty();
    }
}
