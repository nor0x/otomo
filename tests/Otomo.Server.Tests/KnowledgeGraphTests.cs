using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Otomo.Core;
using Otomo.Knowledge.Graph;
using Otomo.Providers.Fake;
using Otomo.TestKit;
using Shouldly;
using static Otomo.Server.Tests.KnowledgeTestApp;

namespace Otomo.Server.Tests;

/// <summary>KN-05: the graph phase: structured extraction per chunk, entity resolution across chunks and description merging.</summary>
public sealed class KnowledgeGraphTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A fake extraction model that "reads" the passage: it names the fixture's entities that appear in it.</summary>
    internal static ScriptedTurn? ExtractFromPassage(IReadOnlyList<ChatMessage> messages, ChatOptions? options)
    {
        if (options?.ResponseFormat is not ChatResponseFormatJson)
        {
            return null;
        }
        var passage = messages[^1].Text;
        var section = passage.Contains("## Engineering", StringComparison.Ordinal) ? "engineering"
            : passage.Contains("## Today", StringComparison.Ordinal) ? "today" : "history";
        var entities = new List<object>();
        var relations = new List<object>();
        void Entity(string match, string name, string type)
        {
            if (passage.Contains(match, StringComparison.OrdinalIgnoreCase))
            {
                entities.Add(new { name, type, description = $"{name} as told in the {section} section." });
            }
        }
        Entity("Ada Lovelace", section == "engineering" ? "ADA LOVELACE" : "Ada Lovelace", "Person");
        Entity("Harbor Society", "Harbor Society", "Organization");
        Entity("Portsmouth", "Portsmouth", "Location");
        Entity("Charles Babbage", "Charles Babbage", "Person");
        Entity("Difference Engine", "Difference Engine", "Technology");
        Entity("lighthouse", "Old Lighthouse", "Spaceship"); // not an entity type of the base: dropped
        if (section == "history")
        {
            relations.Add(new { source = "Ada Lovelace", target = "Harbor Society", type = "FOUNDED", description = "Ada founded the society." });
            relations.Add(new { source = "Harbor Society", target = "Portsmouth", type = "LOCATED_IN", description = "Based in Portsmouth." });
        }
        if (section == "engineering")
        {
            relations.Add(new { source = "Charles Babbage", target = "Difference Engine", type = "DESIGNED", description = "He designed it." });
            relations.Add(new { source = "ADA LOVELACE", target = "Difference Engine", type = "PROGRAMMED", description = "She wrote its first program." });
        }
        if (section == "today")
        {
            relations.Add(new { source = "Harbor Society", target = "Portsmouth", type = "LOCATED_IN", description = "Still meets there." });
        }
        return ScriptedTurn.FromText(JsonSerializer.Serialize(new { entities, relations }));
    }

    [Fact]
    public async Task A_fixture_document_with_known_entities_yields_the_expected_entity_set()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = ExtractFromPassage;
        var (app, events) = Create(models);
        await using var _ = app;
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app, graph: true);
        var file = await UploadAsync(app, "harbor.md", "text/markdown");

        var added = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, null, Ct));
        var document = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Ready);

        document.ChunkCount.ShouldBe(3);
        StatusEvents(events, kb.Id, document.Id).ShouldContain(KnowledgeDocumentStatus.ExtractingGraph);
        var entities = await EntitiesAsync(app, kb);
        entities.Select(e => (e.Name, e.Type, e.MentionCount)).OrderBy(e => e.Name).ShouldBe([
            ("Ada Lovelace", "Person", 2),
            ("Charles Babbage", "Person", 1),
            ("Difference Engine", "Technology", 1),
            ("Harbor Society", "Organization", 3),
            ("Portsmouth", "Location", 2)]);
        entities.Single(e => e.Name == "Ada Lovelace").Description
            .ShouldBe("Ada Lovelace as told in the history section.\nADA LOVELACE as told in the engineering section.");

        var store = app.Services.GetRequiredService<IKnowledgeGraphStore>();
        var ada = GraphExtraction.EntityId(kb.GraphId, "Person", "ada lovelace");
        var neighborhood = await store.NeighborhoodAsync(WellKnownIds.DefaultWorkspace, kb.GraphId, [ada], 1, 100, Ct);
        neighborhood.Edges.Where(e => e.Type == KnowledgeLabels.Relates && e.From == ada)
            .Select(e => e.Data.GetProperty("type").GetString()).Order().ShouldBe(["FOUNDED", "PROGRAMMED"]);
        var located = neighborhood.Edges.Count(e => e.Type == KnowledgeLabels.Relates);
        located.ShouldBeGreaterThan(0);
        var society = GraphExtraction.EntityId(kb.GraphId, "Organization", "harbor society");
        var societyEdges = (await store.NeighborhoodAsync(WellKnownIds.DefaultWorkspace, kb.GraphId, [society], 1, 100, Ct)).Edges;
        societyEdges.Single(e => e.Type == KnowledgeLabels.Relates && e.From == society).Data.GetProperty("weight").GetDouble().ShouldBe(2);

        // Entity vectors: "name: description" is searchable.
        var vector = WordEmbeddingGenerator.Vector("Charles Babbage engineering");
        var hits = await store.VectorSearchAsync(WellKnownIds.DefaultWorkspace, kb.GraphId, KnowledgeLabels.Entity, vector, 1, Ct);
        hits.Single().NodeId.ShouldBe(GraphExtraction.EntityId(kb.GraphId, "Person", "charles babbage"));

        // Reingesting yields the same graph: no duplicate mentions or relations.
        await WithServiceAsync(app, s => s.ReingestAsync(kb.Id, document.Id, Ct));
        await RuntimeTestApp.WaitUntilAsync(async () => (await DocumentAsync(app, document.Id)).IngestTaskId != document.IngestTaskId
            && (await DocumentAsync(app, document.Id)).Status == KnowledgeDocumentStatus.Ready, "the reingest");
        (await EntitiesAsync(app, kb)).Select(e => (e.Name, e.MentionCount)).OrderBy(e => e.Name)
            .ShouldBe([("Ada Lovelace", 2), ("Charles Babbage", 1), ("Difference Engine", 1), ("Harbor Society", 3), ("Portsmouth", 2)]);
        (await store.NeighborhoodAsync(WellKnownIds.DefaultWorkspace, kb.GraphId, [society], 1, 100, Ct)).Edges
            .Count(e => e.Type == KnowledgeLabels.Relates && e.From == society).ShouldBe(1);
    }

    [Fact]
    public async Task Entities_shared_by_two_documents_keep_both_mentions_until_one_is_gone()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = ExtractFromPassage;
        await using var app = RuntimeTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app, graph: true);

        var first = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "One", "# One\n\nAda Lovelace lived in Portsmouth.", KnowledgeSourceKind.Upload, Ct));
        var second = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "Two", "# Two\n\nAda Lovelace met Charles Babbage.", KnowledgeSourceKind.Upload, Ct));
        await WaitForDocumentAsync(app, first.Id, KnowledgeDocumentStatus.Ready);
        await WaitForDocumentAsync(app, second.Id, KnowledgeDocumentStatus.Ready);

        var entities = await EntitiesAsync(app, kb);
        entities.Single(e => e.Name == "Ada Lovelace").MentionCount.ShouldBe(2);
        entities.Single(e => e.Name == "Ada Lovelace").Description.Split('\n').Length.ShouldBe(1, "the same description is not repeated");
    }

    [Fact]
    public async Task Search_finds_ingested_chunks_with_titles_headings_and_entities()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = ExtractFromPassage;
        await using var app = RuntimeTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app, graph: true);
        var file = await UploadAsync(app, "harbor.md", "text/markdown");
        var added = await WithServiceAsync(app, s => s.AddFileAsync(kb.Id, file.Id, null, Ct));
        await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Ready);

        var result = await WithServiceAsync(app, s => s.SearchAsync(
            new Otomo.Knowledge.KnowledgeQuery("Who wrote the first program for the Difference Engine?", [kb.Id, Guid.CreateVersion7()], 2), Ct));

        var top = result.Hits[0];
        top.DocumentId.ShouldBe(added.Id);
        top.DocumentTitle.ShouldBe("harbor", "markdown without front matter keeps the file name as title");
        top.KnowledgeBaseName.ShouldBe(kb.Name);
        top.Headings.ShouldBe(["Harbor history", "Engineering"]);
        top.Text.ShouldContain("first program");
        result.Entities.ShouldContain(e => e.Name == "Difference Engine" && e.Relations.Any(r => r.Type == "<- PROGRAMMED" && r.Target == "Ada Lovelace"));

        (await WithServiceAsync(app, s => s.SearchAsync(new Otomo.Knowledge.KnowledgeQuery("Difference Engine", [Guid.CreateVersion7()]), Ct)))
            .ShouldBe(Otomo.Knowledge.KnowledgeSearchResult.Empty);
    }

    [Fact]
    public async Task A_failing_extraction_model_fails_the_document_with_its_message()
    {
        var models = new ScriptedModels();
        models.For(RuntimeTestApp.ModelId).Responder = (_, _) =>
            new ScriptedTurn { Error = new ScriptedError(Otomo.Providers.ModelCallErrorKind.AuthFailed, "bad chat key") };
        await using var app = RuntimeTestApp.Create(models);
        using var client = await app.AuthenticatedClientAsync();
        var kb = await CreateBaseAsync(app, graph: true);

        var added = await WithServiceAsync(app, s => s.AddTextAsync(kb.Id, "One", "# One\n\nAda Lovelace lived in Portsmouth.", KnowledgeSourceKind.Upload, Ct));
        var failed = await WaitForDocumentAsync(app, added.Id, KnowledgeDocumentStatus.Failed);

        failed.ErrorMessage.ShouldBe("The graph extraction model failed: bad chat key");
        (await NodesAsync(app, kb, KnowledgeLabels.Entity)).ShouldBeEmpty();
    }

    internal static async Task<List<EntityNodeData>> EntitiesAsync(OtomoAppFactory app, Otomo.Core.Entities.KnowledgeBase kb) =>
        [.. (await NodesAsync(app, kb, KnowledgeLabels.Entity)).Select(n => n.Data.Deserialize<EntityNodeData>(OtomoJson.Options)!)];
}
