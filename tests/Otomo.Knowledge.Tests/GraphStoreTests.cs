using Otomo.Knowledge.Graph;
using Shouldly;

namespace Otomo.Knowledge.Tests;

/// <summary>KN-01: the LiteGraph store on both backends.</summary>
public sealed class GraphStoreTests
{
    private static readonly Guid Workspace = Guid.CreateVersion7();
    private const int Dims = 4;

    public static TheoryData<StoreBackend> Backends => [StoreBackend.Sqlite, StoreBackend.Postgres];

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task LiteGraphs_backups_folder_is_in_the_data_folder_and_stays_empty(StoreBackend backend)
    {
        // Found in the DP-07 rehearsal: by default LiteGraph's client creates ./backups/ in the working directory, which
        // is read-only for the systemd unit (/opt/otomo) and the server image (/app), so no document could be indexed.
        await using var t = await TestGraphStore.CreateAsync(backend);
        var folder = Path.Combine(t.DataDirectory, "backups");
        Directory.Exists(folder).ShouldBeFalse();
        await t.Store.EnsureGraphAsync(Workspace, Guid.CreateVersion7(), Dims, TestContext.Current.CancellationToken);
        Directory.Exists(folder).ShouldBeTrue();
        Directory.GetFileSystemEntries(folder).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_new_sqlite_database_is_not_created_with_a_commit_per_schema_statement()
    {
        // Each commit waits for the disk: with LiteGraph's own creation (about 190) the first document of a data folder
        // took over 20 seconds on a busy disk, and knowledge tests timed out in CI on Windows.
        await using var t = await TestGraphStore.CreateAsync(StoreBackend.Sqlite);
        var file = Path.Combine(t.DataDirectory, "knowledge.db");
        await File.WriteAllTextAsync(file + ".new", "left by a crash", TestContext.Current.CancellationToken);

        await t.Store.EnsureGraphAsync(Workspace, Guid.CreateVersion7(), Dims, TestContext.Current.CancellationToken);

        // Commits are appended to the write-ahead log; one per statement makes it about 2.7 MB.
        new FileInfo(file + "-wal").Length.ShouldBeLessThan(500_000);
        Directory.GetFiles(t.DataDirectory, "knowledge.db.new*").ShouldBeEmpty();
    }

    [Fact]
    public async Task Sqlite_stores_created_at_the_same_time_stay_apart()
    {
        // The empty databases are built in LiteGraph's in-memory database, which the whole process shares.
        var ct = TestContext.Current.CancellationToken;
        var stores = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => TestGraphStore.CreateAsync(StoreBackend.Sqlite)));
        try
        {
            var graph = Guid.CreateVersion7();
            var documents = stores.Select((_, i) => Document(Guid.CreateVersion7(), ($"Store number {i}.", [1, 0, 0, 0]))).ToList();
            await Task.WhenAll(stores.Select((s, i) => Task.Run(async () =>
            {
                await s.Store.EnsureGraphAsync(Workspace, graph, Dims, ct);
                await s.Store.ReplaceDocumentAsync(Workspace, graph, documents[i], ct);
            }, ct)));
            for (var i = 0; i < stores.Length; i++)
            {
                var chunks = await stores[i].Store.ListNodesAsync(Workspace, graph, KnowledgeLabels.Chunk, null, ct).ToListAsync(ct);
                chunks.ShouldHaveSingleItem().Id.ShouldBe(documents[i].Chunks[0].ChunkId);
            }
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Inserts_a_document_graph_and_finds_it_by_vector_and_keyword(StoreBackend backend)
    {
        await using var t = await TestGraphStore.CreateAsync(backend);
        var store = t.Store;
        var graph = Guid.CreateVersion7();
        var ct = TestContext.Current.CancellationToken;
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct);
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct); // idempotent

        var doc = Document(Guid.CreateVersion7(),
            ("The quick brown fox jumps over the lazy dog.", [1, 0, 0, 0]),
            ("Graph databases store nodes and edges with properties.", [0, 1, 0, 0]),
            ("Vector search finds similar embeddings quickly.", [0, 0, 1, 0]));
        await store.ReplaceDocumentAsync(Workspace, graph, doc, ct);

        var vector = await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, [0.1f, 0.9f, 0, 0], 2, ct);
        vector.Count.ShouldBe(2);
        vector[0].NodeId.ShouldBe(doc.Chunks[1].ChunkId);
        vector[0].Score.ShouldBeGreaterThan(vector[1].Score);
        vector[0].Data.GetProperty("text").GetString().ShouldBe("Graph databases store nodes and edges with properties.");
        vector[0].Data.GetProperty("headings")[0].GetString().ShouldBe("Intro");
        vector[0].Data.GetProperty("documentId").GetGuid().ShouldBe(doc.Document.DocumentId);

        var keyword = await store.KeywordSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, "Which EDGES does a graph have?", 5, ct);
        keyword.Count.ShouldBeGreaterThan(0);
        keyword[0].NodeId.ShouldBe(doc.Chunks[1].ChunkId);
        (await store.KeywordSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, "zebra", 5, ct)).ShouldBeEmpty();
        (await store.KeywordSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, "  ?! ", 5, ct)).ShouldBeEmpty();

        var chunks = await store.ListNodesAsync(Workspace, graph, KnowledgeLabels.Chunk, doc.Document.DocumentId, ct).ToListAsync(ct);
        chunks.Select(c => c.Id).ShouldBe(doc.Chunks.Select(c => c.ChunkId));
        var neighborhood = await store.NeighborhoodAsync(Workspace, graph, [doc.DocumentNodeId], 1, 50, ct);
        neighborhood.Nodes.Count.ShouldBe(4);
        neighborhood.Edges.Count(e => e.Type == KnowledgeLabels.HasChunk).ShouldBe(3);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Replacing_and_deleting_a_document_removes_its_nodes_by_tag(StoreBackend backend)
    {
        await using var t = await TestGraphStore.CreateAsync(backend);
        var store = t.Store;
        var graph = Guid.CreateVersion7();
        var ct = TestContext.Current.CancellationToken;
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct);
        var documentId = Guid.CreateVersion7();
        var other = Document(Guid.CreateVersion7(), ("Another document about zebras.", [0, 0, 0, 1]));
        await store.ReplaceDocumentAsync(Workspace, graph, other, ct);

        var first = Document(documentId, ("Old text about otters.", [1, 0, 0, 0]), ("More otters.", [1, 0, 0, 0]));
        await store.ReplaceDocumentAsync(Workspace, graph, first, ct);
        // A rerun writes the same nodes again.
        await store.ReplaceDocumentAsync(Workspace, graph, first, ct);
        var second = Document(documentId, ("New text about beavers.", [0, 1, 0, 0]));
        await store.ReplaceDocumentAsync(Workspace, graph, second, ct);

        (await store.KeywordSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, "otters", 5, ct)).ShouldBeEmpty();
        (await store.KeywordSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, "beavers", 5, ct)).Single().NodeId.ShouldBe(second.Chunks[0].ChunkId);
        var vector = await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, [1, 0, 0, 0], 10, ct);
        vector.Select(v => v.NodeId).ShouldBe([second.Chunks[0].ChunkId, other.Chunks[0].ChunkId], ignoreOrder: true);

        await store.DeleteDocumentAsync(Workspace, graph, documentId, ct);
        (await store.ListNodesAsync(Workspace, graph, KnowledgeLabels.Chunk, documentId, ct).ToListAsync(ct)).ShouldBeEmpty();
        (await store.GetNodesAsync(Workspace, graph, [second.DocumentNodeId], ct)).ShouldBeEmpty();
        (await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, [1, 0, 0, 0], 10, ct)).Single().NodeId.ShouldBe(other.Chunks[0].ChunkId);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Entities_are_upserted_linked_and_pruned_with_their_last_document(StoreBackend backend)
    {
        await using var t = await TestGraphStore.CreateAsync(backend);
        var store = t.Store;
        var graph = Guid.CreateVersion7();
        var ct = TestContext.Current.CancellationToken;
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct);
        var a = Document(Guid.CreateVersion7(), ("Ada Lovelace worked with Charles Babbage.", [1, 0, 0, 0]));
        var b = Document(Guid.CreateVersion7(), ("Babbage designed the Analytical Engine.", [0, 1, 0, 0]));
        await store.ReplaceDocumentAsync(Workspace, graph, a, ct);
        await store.ReplaceDocumentAsync(Workspace, graph, b, ct);
        var ada = Guid.CreateVersion7();
        var babbage = Guid.CreateVersion7();

        await store.UpsertEntitiesAsync(Workspace, graph, new EntityGraphPatch(a.Document.DocumentId,
            [Entity(ada, "Ada Lovelace", [0.9f, 0.1f, 0, 0]), Entity(babbage, "Charles Babbage", [0.1f, 0.9f, 0, 0])],
            [new(a.Chunks[0].ChunkId, ada), new(a.Chunks[0].ChunkId, babbage)],
            [new(ada, babbage, "WORKED_WITH", "collaborated on the engine", 1)]), ct);
        // The second document mentions Babbage again; no vector keeps the stored one.
        await store.UpsertEntitiesAsync(Workspace, graph, new EntityGraphPatch(b.Document.DocumentId,
            [Entity(babbage, "Charles Babbage", null) with { Data = Entity(babbage, "Charles Babbage", null).Data with { Description = "mathematician; designer of engines" } }],
            [new(b.Chunks[0].ChunkId, babbage)], []), ct);

        var entities = await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Entity, [0, 1, 0, 0], 5, ct);
        entities[0].NodeId.ShouldBe(babbage);
        entities[0].Data.GetProperty("mentionCount").GetInt32().ShouldBe(2);
        entities[0].Data.GetProperty("description").GetString().ShouldBe("mathematician; designer of engines");
        var around = await store.NeighborhoodAsync(Workspace, graph, [ada], 1, 50, ct);
        around.Edges.ShouldContain(e => e.Type == KnowledgeLabels.Relates && e.From == ada && e.To == babbage && e.Data.GetProperty("type").GetString() == "WORKED_WITH");
        (await store.GetDocumentEntityIdsAsync(Workspace, graph, a.Document.DocumentId, ct)).ShouldBe([ada, babbage], ignoreOrder: true);
        (await store.TopEntitiesAsync(Workspace, graph, 1, ct)).Single().Id.ShouldBe(babbage);

        await store.DeleteDocumentAsync(Workspace, graph, a.Document.DocumentId, ct);
        var left = await store.GetNodesAsync(Workspace, graph, [ada, babbage], ct);
        left.Single().Id.ShouldBe(babbage);
        left[0].Data.GetProperty("mentionCount").GetInt32().ShouldBe(1);
        (await store.NeighborhoodAsync(Workspace, graph, [babbage], 1, 50, ct)).Edges.ShouldNotContain(e => e.Type == KnowledgeLabels.Relates);
        (await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Entity, [0.1f, 0.9f, 0, 0], 5, ct)).Single().NodeId.ShouldBe(babbage);

        // A changed vector replaces the stored one. The patch is the document's whole entity graph: rerunning it adds no edges.
        var again = new EntityGraphPatch(b.Document.DocumentId, [Entity(babbage, "Charles Babbage", [0, 0, 0, 1])], [new(b.Chunks[0].ChunkId, babbage)], []);
        await store.UpsertEntitiesAsync(Workspace, graph, again, ct);
        await store.UpsertEntitiesAsync(Workspace, graph, again, ct);
        var moved = await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Entity, [0, 0, 0, 1], 5, ct);
        moved.Single().Score.ShouldBeGreaterThan(0.99);
        moved[0].Data.GetProperty("mentionCount").GetInt32().ShouldBe(1);
        (await store.GetMentioningChunksAsync(Workspace, graph, [babbage], 10, ct))[babbage].ShouldBe([b.Chunks[0].ChunkId]);

        // A patch without the document's mentions removes them; the entity is pruned when nothing mentions it.
        await store.UpsertEntitiesAsync(Workspace, graph, new EntityGraphPatch(b.Document.DocumentId, [], [], []), ct);
        await store.PruneEntitiesAsync(Workspace, graph, [babbage], ct);
        (await store.GetNodesAsync(Workspace, graph, [babbage], ct)).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task One_workspace_never_reads_another_workspaces_graph(StoreBackend backend)
    {
        await using var t = await TestGraphStore.CreateAsync(backend);
        var store = t.Store;
        var ct = TestContext.Current.CancellationToken;
        var mine = Guid.CreateVersion7();
        var theirs = Guid.CreateVersion7();
        var graph = Guid.CreateVersion7();
        await store.EnsureGraphAsync(mine, graph, Dims, ct);
        // The other workspace has a tenant and a graph of its own.
        await store.EnsureGraphAsync(theirs, Guid.CreateVersion7(), Dims, ct);
        var doc = Document(Guid.CreateVersion7(), ("Secret plans of workspace one.", [1, 0, 0, 0]));
        await store.ReplaceDocumentAsync(mine, graph, doc, ct);

        (await store.VectorSearchAsync(theirs, graph, KnowledgeLabels.Chunk, [1, 0, 0, 0], 5, ct)).ShouldBeEmpty();
        (await store.KeywordSearchAsync(theirs, graph, KnowledgeLabels.Chunk, "secret plans", 5, ct)).ShouldBeEmpty();
        (await store.GetNodesAsync(theirs, graph, [doc.Chunks[0].ChunkId, doc.DocumentNodeId], ct)).ShouldBeEmpty();
        (await store.ListNodesAsync(theirs, graph, KnowledgeLabels.Chunk, null, ct).ToListAsync(ct)).ShouldBeEmpty();
        (await store.NeighborhoodAsync(theirs, graph, [doc.DocumentNodeId], 2, 50, ct)).Nodes.ShouldBeEmpty();
        (await store.TopEntitiesAsync(theirs, graph, 10, ct)).ShouldBeEmpty();
        // Writing or deleting through another workspace changes nothing.
        await store.DeleteDocumentAsync(theirs, graph, doc.Document.DocumentId, ct);
        await store.DeleteGraphAsync(theirs, graph, ct);
        await Should.ThrowAsync<Exception>(() => store.ReplaceDocumentAsync(theirs, graph, Document(Guid.CreateVersion7(), ("x", [0, 1, 0, 0])), ct));
        await Should.ThrowAsync<Exception>(() => store.EnsureGraphAsync(theirs, graph, Dims, ct));
        (await store.VectorSearchAsync(mine, graph, KnowledgeLabels.Chunk, [1, 0, 0, 0], 5, ct)).Single().NodeId.ShouldBe(doc.Chunks[0].ChunkId);
    }

    [Theory]
    [MemberData(nameof(Backends))]
    public async Task Deleting_a_graph_removes_everything(StoreBackend backend)
    {
        await using var t = await TestGraphStore.CreateAsync(backend);
        var store = t.Store;
        var ct = TestContext.Current.CancellationToken;
        var graph = Guid.CreateVersion7();
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct);
        var doc = Document(Guid.CreateVersion7(), ("Something to forget.", [1, 0, 0, 0]));
        await store.ReplaceDocumentAsync(Workspace, graph, doc, ct);

        await store.DeleteGraphAsync(Workspace, graph, ct);
        await store.DeleteGraphAsync(Workspace, graph, ct); // a missing graph is ignored

        (await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, [1, 0, 0, 0], 5, ct)).ShouldBeEmpty();
        (await store.GetNodesAsync(Workspace, graph, [doc.Chunks[0].ChunkId], ct)).ShouldBeEmpty();
        if (t.IndexDirectory is { } dir)
        {
            Directory.GetFiles(dir).Select(Path.GetFileName).ShouldBeEmpty();
        }
        // The same chunk IDs can be written to a new graph afterwards.
        var next = Guid.CreateVersion7();
        await store.EnsureGraphAsync(Workspace, next, Dims, ct);
        await store.ReplaceDocumentAsync(Workspace, next, doc, ct);
        (await store.VectorSearchAsync(Workspace, next, KnowledgeLabels.Chunk, [1, 0, 0, 0], 5, ct)).Single().NodeId.ShouldBe(doc.Chunks[0].ChunkId);
    }

    [Fact]
    public async Task Vector_search_keeps_working_for_many_chunks_with_the_index()
    {
        await using var t = await TestGraphStore.CreateAsync(StoreBackend.Sqlite);
        var store = t.Store;
        var ct = TestContext.Current.CancellationToken;
        var graph = Guid.CreateVersion7();
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct);
        var random = new Random(7);
        var chunks = Enumerable.Range(0, 300).Select(i => ($"chunk number {i}", new[] { (float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble() })).ToArray();
        var doc = Document(Guid.CreateVersion7(), chunks);
        await store.ReplaceDocumentAsync(Workspace, graph, doc, ct);

        var target = doc.Chunks[123];
        var hits = await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, target.Vector, 5, ct);
        hits[0].NodeId.ShouldBe(target.ChunkId);
        hits.Count.ShouldBe(5);
    }

    [Fact]
    public async Task A_document_over_the_transaction_limit_is_written_and_replaced_in_batches()
    {
        var dir = Path.Combine(Path.GetTempPath(), "otomo-kn-" + Guid.NewGuid().ToString("N"));
        await using var store = new LiteGraphKnowledgeStore(KnowledgeGraphConnection.Sqlite(dir), Microsoft.Extensions.Logging.Abstractions.NullLogger<LiteGraphKnowledgeStore>.Instance)
        {
            TransactionLimit = 25,
        };
        var ct = TestContext.Current.CancellationToken;
        var graph = Guid.CreateVersion7();
        await store.EnsureGraphAsync(Workspace, graph, Dims, ct);
        // 3 operations per chunk (the node, HAS_CHUNK and NEXT): 40 chunks need 5 transactions.
        var documentId = Guid.CreateVersion7();
        var big = Document(documentId, [.. Enumerable.Range(0, 40).Select(i => ($"part {i} of the manual", new float[] { 1, i % 7, 0, 0 }))]);
        await store.ReplaceDocumentAsync(Workspace, graph, big, ct);
        (await store.ListNodesAsync(Workspace, graph, KnowledgeLabels.Chunk, documentId, ct).ToListAsync(ct)).Count.ShouldBe(40);
        (await store.NeighborhoodAsync(Workspace, graph, [big.DocumentNodeId], 1, 100, ct)).Edges.Count(e => e.Type == KnowledgeLabels.HasChunk).ShouldBe(40);
        (await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, [1, 3, 0, 0], 50, ct)).Count.ShouldBe(40);

        var small = Document(documentId, ("the short manual", [0, 0, 1, 0]));
        await store.ReplaceDocumentAsync(Workspace, graph, small, ct);
        (await store.ListNodesAsync(Workspace, graph, KnowledgeLabels.Chunk, documentId, ct).ToListAsync(ct)).Single().Id.ShouldBe(small.Chunks[0].ChunkId);
        (await store.VectorSearchAsync(Workspace, graph, KnowledgeLabels.Chunk, [1, 3, 0, 0], 50, ct)).Single().NodeId.ShouldBe(small.Chunks[0].ChunkId);
        await store.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(dir, recursive: true);
    }

    internal static DocumentGraph Document(Guid documentId, params (string Text, float[] Vector)[] chunks)
    {
        var offset = 0;
        var nodes = chunks.Select((c, i) =>
        {
            var data = new ChunkNodeData(documentId, i, c.Text, ["Intro"], null, offset, offset + c.Text.Length, c.Text.Length / 4);
            offset += c.Text.Length;
            return new ChunkNode(Guid.CreateVersion7(), data, c.Vector);
        }).ToList();
        return new DocumentGraph(Guid.CreateVersion7(), new DocumentNodeData(documentId, "Doc", "Upload", null, "text/markdown", null), nodes);
    }

    private static EntityNode Entity(Guid id, string name, float[]? vector) =>
        new(id, new EntityNodeData(name, name.ToLowerInvariant(), "Person", $"{name} description", 0), vector);
}
