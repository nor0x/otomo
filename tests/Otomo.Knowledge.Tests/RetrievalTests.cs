using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Knowledge.Graph;
using Otomo.Knowledge.Retrieval;
using Otomo.Providers;
using Otomo.TestKit;
using Shouldly;

namespace Otomo.Knowledge.Tests;

/// <summary>KN-06: hybrid retrieval: RRF fusion, keyword and vector modes, the graph boost, entities and deduplication.</summary>
public sealed class RetrievalTests : IAsyncLifetime
{
    private static readonly Guid Workspace = Guid.CreateVersion7();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private TestGraphStore _store = null!;
    private KnowledgeRetriever _retriever = null!;
    private readonly Dictionary<Guid, string> _titles = [];
    private readonly Dictionary<string, Guid> _chunks = [];
    private readonly WordEmbeddingGenerator _embeddings = new();

    private KnowledgeBase _animals = null!;
    private KnowledgeBase _machines = null!;
    private Guid _otters, _pumps, _harbor, _glaciers, _society, _ada;

    public async ValueTask InitializeAsync()
    {
        _store = await TestGraphStore.CreateAsync(StoreBackend.Sqlite);
        _retriever = new KnowledgeRetriever(_store.Store, new EmbeddingsOnly(_embeddings), NullLogger<KnowledgeRetriever>.Instance);

        _animals = Base("Animals", graph: true);
        _machines = Base("Machines", graph: false);
        foreach (var kb in new[] { _animals, _machines })
        {
            await _store.Store.EnsureGraphAsync(Workspace, kb.GraphId, WordEmbeddingGenerator.DefaultDimensions, Ct);
        }
        _otters = await AddAsync(_animals, "Otters",
            ("otters-rocks", "Sea otters use rocks to crack open shellfish on their bellies."),
            ("otters-sleep", "Otters sleep holding paws so they do not drift apart in kelp forests."));
        _harbor = await AddAsync(_animals, "Harbor",
            ("harbor-founded", "Ada Lovelace founded the Harbor Society in Portsmouth."),
            ("harbor-meets", "The society meets every spring near the docks to count seals."));
        _glaciers = await AddAsync(_animals, "Glaciers", overlap: 20,
            ("glacier-0", "Glaciers carve valleys slowly as glaciers move downhill over many years."),
            ("glacier-1", "Glaciers move downhill and glaciers leave moraines of rock behind them."),
            ("glacier-2", "Glaciers leave moraines; melting glaciers feed rivers in summer months."));
        _pumps = await AddAsync(_machines, "Pumps",
            ("pump-valve", "The XJ9 valve controls water pressure in the pump housing."),
            ("pump-seals", "Pump maintenance requires checking every seal monthly for leaks."));

        _society = GraphExtraction.EntityId(_animals.GraphId, "Organization", "harbor society");
        _ada = GraphExtraction.EntityId(_animals.GraphId, "Person", "ada lovelace");
        await _store.Store.UpsertEntitiesAsync(Workspace, _animals.GraphId, new EntityGraphPatch(
            _harbor,
            [
                Entity(_society, "Harbor Society", "Organization", "A club of seal counters that meets near the docks."),
                Entity(_ada, "Ada Lovelace", "Person", "A mathematician who founded a club."),
            ],
            [new MentionEdge(_chunks["harbor-founded"], _society), new MentionEdge(_chunks["harbor-founded"], _ada), new MentionEdge(_chunks["harbor-meets"], _society)],
            [new RelationEdge(_ada, _society, "FOUNDED", "Ada founded the society.", 1)]), Ct);
    }

    public async ValueTask DisposeAsync() => await _store.DisposeAsync();

    [Fact]
    public async Task Auto_fuses_vector_and_keyword_ranks_with_rrf()
    {
        var result = await SearchAsync("otters crack shellfish with rocks", [_animals, _machines], 4);

        result.Hits[0].ChunkId.ShouldBe(_chunks["otters-rocks"]);
        result.Hits[0].Score.ShouldBe(1.0, 1e-6, "first in both lists is the top of the normalized RRF scale");
        result.Hits[0].DocumentTitle.ShouldBe("Otters");
        result.Hits[0].KnowledgeBaseName.ShouldBe("Animals");
        result.Hits.Select(h => h.Score).ShouldBeInOrder(SortDirection.Descending);
        result.Hits.Count.ShouldBeLessThanOrEqualTo(4);
        _embeddings.Calls.ShouldBe(1, "bases with the same embedding model share the query embedding");
    }

    [Fact]
    public async Task Keyword_mode_finds_exact_terms_and_vector_mode_finds_similar_text()
    {
        var keyword = await SearchAsync("XJ9", [_animals, _machines], 3, RetrievalMode.Keyword);
        keyword.Hits.Single().ChunkId.ShouldBe(_chunks["pump-valve"]);
        keyword.Entities.ShouldBeEmpty();
        _embeddings.Calls.ShouldBe(0, "keyword mode does not embed the query");

        var vector = await SearchAsync("seal checks for pump leaks", [_machines], 1, RetrievalMode.Vector);
        vector.Hits.Single().ChunkId.ShouldBe(_chunks["pump-seals"]);
        vector.Hits[0].Score.ShouldBeInRange(0.0, 1.0);
    }

    [Fact]
    public async Task Chunks_mentioning_found_entities_get_the_graph_boost_and_entities_are_summarized()
    {
        const string query = "Harbor Society seal counting";
        var plain = await SearchAsync(query, [Copy(_animals, graph: false)], 8);
        var boosted = await SearchAsync(query, [_animals], 8);

        var before = plain.Hits.Single(h => h.ChunkId == _chunks["harbor-meets"]).Score;
        var after = boosted.Hits.Single(h => h.ChunkId == _chunks["harbor-meets"]).Score;
        after.ShouldBe(before + KnowledgeRetriever.GraphBoost, 1e-6);
        plain.Entities.ShouldBeEmpty();

        var society = boosted.Entities[0];
        society.EntityId.ShouldBe(_society);
        society.Name.ShouldBe("Harbor Society");
        society.Type.ShouldBe("Organization");
        society.KnowledgeBaseId.ShouldBe(_animals.Id);
        society.Relations.ShouldBe([new EntityRelationSummary("<- FOUNDED", "Ada Lovelace", "Ada founded the society.")]);
        var ada = boosted.Entities.SingleOrDefault(e => e.EntityId == _ada);
        ada?.Relations.ShouldBe([new EntityRelationSummary("FOUNDED", "Harbor Society", "Ada founded the society.")]);
    }

    [Fact]
    public async Task Graph_mode_returns_the_chunks_that_mention_the_found_entities()
    {
        var result = await SearchAsync("Harbor Society club", [_animals, _machines], 8, RetrievalMode.Graph);

        result.Hits.Select(h => h.ChunkId).ShouldBe([_chunks["harbor-founded"], _chunks["harbor-meets"]], ignoreOrder: true);
        result.Entities.ShouldContain(e => e.EntityId == _society);
    }

    [Fact]
    public async Task Overlapping_neighbor_chunks_count_once()
    {
        var result = await SearchAsync("glaciers move downhill leaving moraines", [_animals], 3);

        var glacierHits = result.Hits.Where(h => h.DocumentId == _glaciers).Select(h => _chunks.Single(c => c.Value == h.ChunkId).Key).ToList();
        glacierHits.ShouldNotBeEmpty();
        // glacier-1 overlaps both neighbors: whichever ranks first is kept, its overlapping neighbors are not.
        string.Join(",", glacierHits.Order()).ShouldBeOneOf("glacier-1", "glacier-0,glacier-2", "glacier-0", "glacier-2");
        result.Hits.Count.ShouldBe(3, "dropped neighbors are replaced by the next candidates");
    }

    [Fact]
    public async Task Hits_of_deleted_documents_empty_queries_and_other_workspaces_return_nothing()
    {
        _titles.Remove(_otters);
        var result = await SearchAsync("otters crack shellfish with rocks", [_animals], 8);
        result.Hits.ShouldNotContain(h => h.DocumentId == _otters);

        (await SearchAsync("   ", [_animals], 8)).ShouldBe(KnowledgeSearchResult.Empty);
        (await SearchAsync("otters", [], 8)).ShouldBe(KnowledgeSearchResult.Empty);
        var other = await _retriever.SearchAsync(Guid.CreateVersion7(), [_animals], "Harbor Society", 8, RetrievalMode.Auto, Titles, Ct);
        other.Hits.ShouldBeEmpty();
        other.Entities.ShouldBeEmpty();
    }

    private Task<KnowledgeSearchResult> SearchAsync(string query, KnowledgeBase[] bases, int topK, RetrievalMode mode = RetrievalMode.Auto) =>
        _retriever.SearchAsync(Workspace, bases, query, topK, mode, Titles, Ct);

    private Task<IReadOnlyDictionary<Guid, string>> Titles(IReadOnlyCollection<Guid> ids, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(ids.Where(_titles.ContainsKey).ToDictionary(id => id, id => _titles[id]));

    private async Task<Guid> AddAsync(KnowledgeBase kb, string title, params (string Key, string Text)[] chunks) =>
        await AddAsync(kb, title, 0, chunks);

    private async Task<Guid> AddAsync(KnowledgeBase kb, string title, int overlap, params (string Key, string Text)[] chunks)
    {
        var documentId = Guid.CreateVersion7();
        var offset = 0;
        var nodes = new List<ChunkNode>();
        for (var i = 0; i < chunks.Length; i++)
        {
            var (key, text) = chunks[i];
            var start = Math.Max(0, offset - overlap);
            var data = new ChunkNodeData(documentId, i, text, [title], null, start, start + text.Length, text.Length / 4);
            offset = start + text.Length;
            var id = Guid.CreateVersion7();
            _chunks[key] = id;
            nodes.Add(new ChunkNode(id, data, WordEmbeddingGenerator.Vector(KnowledgeText.EmbeddingInput([title], text))));
        }
        await _store.Store.ReplaceDocumentAsync(Workspace, kb.GraphId,
            new DocumentGraph(Guid.CreateVersion7(), new DocumentNodeData(documentId, title, "Upload", null, "text/markdown", null), nodes), Ct);
        _titles[documentId] = title;
        return documentId;
    }

    private static EntityNode Entity(Guid id, string name, string type, string description) =>
        new(id, new EntityNodeData(name, GraphExtraction.Normalize(name), type, description, 0),
            WordEmbeddingGenerator.Vector(GraphExtraction.EmbeddingInput(name, description)));

    private static KnowledgeBase Base(string name, bool graph) => new()
    {
        Id = Guid.CreateVersion7(),
        WorkspaceId = Workspace,
        Name = name,
        GraphId = Guid.CreateVersion7(),
        EmbeddingModel = new ModelRef(Guid.Empty, "test-embed"),
        EmbeddingDimensions = WordEmbeddingGenerator.DefaultDimensions,
        GraphExtraction = new GraphExtractionSettings { Enabled = graph },
    };

    private static KnowledgeBase Copy(KnowledgeBase kb, bool graph) => new()
    {
        Id = kb.Id,
        WorkspaceId = kb.WorkspaceId,
        Name = kb.Name,
        GraphId = kb.GraphId,
        EmbeddingModel = kb.EmbeddingModel,
        EmbeddingDimensions = kb.EmbeddingDimensions,
        GraphExtraction = kb.GraphExtraction with { Enabled = graph },
    };

    private sealed class EmbeddingsOnly(IEmbeddingGenerator<string, Embedding<float>> generator) : IModelClientFactory
    {
        public ValueTask<IChatClient> GetChatClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRef model, ModelCallContext context, CancellationToken ct) =>
            ValueTask.FromResult(generator);

        public void Evict(Guid connectionId) { }
    }
}
