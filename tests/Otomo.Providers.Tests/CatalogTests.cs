using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Catalog;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>MP-03 (catalog, merge, precedence) and MP-04 (discovery and refresh).</summary>
public sealed class CatalogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("*", "anything", true)]
    [InlineData("claude-*", "claude-sonnet-4-5", true)]
    [InlineData("claude-*", "gpt-5", false)]
    [InlineData("gpt-5*-mini*", "gpt-5.1-mini-2025", true)]
    [InlineData("gpt-5*-mini*", "gpt-5", false)]
    [InlineData("*embed*", "nomic-embed-text", true)]
    [InlineData("text-embedding-3-small", "text-embedding-3-small", true)]
    [InlineData("text-embedding-3-small", "text-embedding-3-small-2", false)]
    [InlineData("a*b", "ab", true)]
    [InlineData("a*b*b", "ab", false)]
    public void Glob_matches(string pattern, string value, bool expected) => Glob.IsMatch(pattern, value).ShouldBe(expected);

    [Fact]
    public void Exact_match_wins_then_the_longest_pattern()
    {
        var known = new KnownModels(new KnownModelsDocument(1,
        [
            new KnownModel { ProviderKind = ProviderKind.OpenAI, ModelIdPattern = "gpt-*", ContextWindow = 1 },
            new KnownModel { ProviderKind = ProviderKind.OpenAI, ModelIdPattern = "gpt-5*", ContextWindow = 2 },
            new KnownModel { ProviderKind = ProviderKind.OpenAI, ModelIdPattern = "gpt-5-mini", ContextWindow = 3 },
            new KnownModel { ProviderKind = ProviderKind.Anthropic, ModelIdPattern = "gpt-5-mini-long-pattern*", ContextWindow = 4 },
        ]));

        known.Match(ProviderKind.OpenAI, "gpt-5-mini")!.ContextWindow.ShouldBe(3);
        known.Match(ProviderKind.OpenAI, "gpt-5-nano")!.ContextWindow.ShouldBe(2);
        known.Match(ProviderKind.OpenAI, "gpt-4o")!.ContextWindow.ShouldBe(1);
        known.Match(ProviderKind.OpenAI, "o3").ShouldBeNull();
    }

    [Fact]
    public void Embedded_catalog_loads_and_prices_well_known_models()
    {
        var known = KnownModels.Embedded;
        known.Version.ShouldBeGreaterThan(0);
        known.Match(ProviderKind.Anthropic, "claude-opus-4-1-20250805")!.InputPricePerMTokUsd.ShouldBe(15m);
        known.Match(ProviderKind.Anthropic, "claude-sonnet-4-5-20250929")!.OutputPricePerMTokUsd.ShouldBe(15m);
        known.Match(ProviderKind.OpenAI, "gpt-5-mini")!.InputPricePerMTokUsd.ShouldBe(0.25m);
        known.Match(ProviderKind.OpenAI, "text-embedding-3-large")!.EmbeddingDimensions.ShouldBe(3072);
    }

    [Fact]
    public void Discovered_values_win_over_the_catalog_and_fill_gaps_from_it()
    {
        var known = new KnownModel { ContextWindow = 200_000, SupportsTools = true, InputPricePerMTokUsd = 3m, OutputPricePerMTokUsd = 15m };
        var discovered = new DiscoveredModel("m") { ContextWindow = 1_000_000, InputPricePerMTokUsd = 2.5m };
        var row = new ModelInfo { ModelId = "m", Source = ModelInfoSource.Discovered };

        ModelInfoMerger.Apply(row, discovered, known, Now).ShouldBeTrue();

        row.ContextWindow.ShouldBe(1_000_000);
        row.InputPricePerMTokMicroUsd.ShouldBe(2_500_000);
        row.OutputPricePerMTokMicroUsd.ShouldBe(15_000_000);
        row.SupportsTools.ShouldBeTrue();
        row.DisplayName.ShouldBe("m");
        row.FetchedAt.ShouldBe(Now);
    }

    [Fact]
    public void Manual_values_win_over_discovery_and_the_catalog()
    {
        var row = new ModelInfo { ModelId = "m", Source = ModelInfoSource.Manual, ContextWindow = 8_000, InputPricePerMTokMicroUsd = 1 };

        ModelInfoMerger.Apply(row, new DiscoveredModel("m") { ContextWindow = 1_000_000, InputPricePerMTokUsd = 2.5m },
            new KnownModel { ContextWindow = 200_000 }, Now).ShouldBeFalse();

        row.ContextWindow.ShouldBe(8_000);
        row.InputPricePerMTokMicroUsd.ShouldBe(1);
        row.FetchedAt.ShouldBe(Now);
    }

    [Fact]
    public async Task Refresh_adds_updates_and_hides_models()
    {
        await using var host = ProviderTestHost.Create(TestKit.ReplayHttpMessageHandler.FromFixtures("openai", "models", "models"));
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "gpt-4.1", DisplayName = "old name", Source = ModelInfoSource.Discovered });
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "gpt-3.5-turbo", DisplayName = "gone", Source = ModelInfoSource.Discovered });
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "o4-mini", DisplayName = "My o4", Source = ModelInfoSource.Manual, ContextWindow = 1 });

        var result = await host.Catalog().RefreshAsync(connection.Id, Ct);

        // gpt-5-mini and text-embedding-3-small are new; realtime, whisper and dall-e are filtered out.
        result.ShouldBe(new RefreshResult(Added: 2, Updated: 1, Removed: 1));
        var models = host.Store.Models.ToDictionary(m => m.ModelId);
        models.Keys.ShouldBe(["gpt-4.1", "gpt-3.5-turbo", "o4-mini", "gpt-5-mini", "text-embedding-3-small"], ignoreOrder: true);
        models["gpt-4.1"].DisplayName.ShouldBe("gpt-4.1");
        models["gpt-4.1"].InputPricePerMTokMicroUsd.ShouldBe(2_000_000);
        models["gpt-3.5-turbo"].Hidden.ShouldBeTrue();
        models["o4-mini"].DisplayName.ShouldBe("My o4");
        models["o4-mini"].ContextWindow.ShouldBe(1);
        models["text-embedding-3-small"].IsEmbedding.ShouldBeTrue();
        models["text-embedding-3-small"].EmbeddingDimensions.ShouldBe(1536);
        models["gpt-5-mini"].SupportsReasoning.ShouldBeTrue();
        host.Secrets.RevealPurposes.ShouldContain($"provider:{connection.Id}");

        // A second refresh with the same answer changes nothing.
        (await host.Catalog().RefreshAsync(connection.Id, Ct)).ShouldBe(new RefreshResult(0, 0, 0));
    }

    [Fact]
    public async Task Manual_models_missing_from_discovery_stay_visible()
    {
        await using var host = ProviderTestHost.FromFixtures("openai-compatible", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:1234/v1");
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "added-by-hand", Source = ModelInfoSource.Manual });

        (await host.Catalog().RefreshAsync(connection.Id, Ct)).Removed.ShouldBe(0);
        host.Store.Models.Single(m => m.ModelId == "added-by-hand").Hidden.ShouldBeFalse();
    }

    [Fact]
    public async Task A_model_that_comes_back_is_shown_again()
    {
        await using var host = ProviderTestHost.FromFixtures("openai-compatible", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAICompatible, "http://localhost:1234/v1");
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "qwen2.5-7b-instruct", Hidden = true, Source = ModelInfoSource.Discovered });

        var result = await host.Catalog().RefreshAsync(connection.Id, Ct);

        result.ShouldBe(new RefreshResult(Added: 1, Updated: 1, Removed: 0));
        host.Store.Models.Single(m => m.ModelId == "qwen2.5-7b-instruct").Hidden.ShouldBeFalse();
        host.Store.Models.Single(m => m.ModelId == "nomic-embed-text-v1.5").IsEmbedding.ShouldBeTrue();
    }

    [Fact]
    public async Task Anthropic_discovery_pages_through_the_list()
    {
        await using var host = ProviderTestHost.FromFixtures("anthropic", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);

        (await host.Catalog().RefreshAsync(connection.Id, Ct)).Added.ShouldBe(3);

        var opus = host.Store.Models.Single(m => m.ModelId == "claude-opus-4-5-20251101");
        opus.DisplayName.ShouldBe("Claude Opus 4.5");
        opus.InputPricePerMTokMicroUsd.ShouldBe(5_000_000);
        opus.SupportsTools.ShouldBeTrue();
        host.Http.Requests[0].Headers["x-api-key"].ShouldBe("sk-test-key-1234567890");
        host.Http.Requests[1].Uri.Query.ShouldContain("after_id=claude-sonnet-4-5-20250929");
    }

    [Fact]
    public async Task OpenRouter_discovery_reads_context_capabilities_and_prices()
    {
        await using var host = ProviderTestHost.FromFixtures("openrouter", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.OpenRouter);

        await host.Catalog().RefreshAsync(connection.Id, Ct);

        var sonnet = host.Store.Models.Single(m => m.ModelId == "anthropic/claude-sonnet-4.5");
        sonnet.DisplayName.ShouldBe("Anthropic: Claude Sonnet 4.5");
        sonnet.ContextWindow.ShouldBe(1_000_000);
        sonnet.MaxOutputTokens.ShouldBe(64_000);
        (sonnet.SupportsTools, sonnet.SupportsVision, sonnet.SupportsReasoning).ShouldBe((true, true, true));
        sonnet.InputPricePerMTokMicroUsd.ShouldBe(3_000_000);
        sonnet.OutputPricePerMTokMicroUsd.ShouldBe(15_000_000);
        sonnet.CachedInputPricePerMTokMicroUsd.ShouldBe(300_000);
        var llama = host.Store.Models.Single(m => m.ModelId == "meta-llama/llama-3.1-8b-instruct");
        (llama.SupportsTools, llama.SupportsVision).ShouldBe((false, false));
        llama.InputPricePerMTokMicroUsd.ShouldBe(20_000);
        host.Store.Models.Single(m => m.ModelId == "openai/text-embedding-3-small").IsEmbedding.ShouldBeTrue();
    }

    [Fact]
    public async Task OpenRouter_refresh_reads_the_keys_credit_and_a_failed_read_changes_nothing()
    {
        await using (var host = ProviderTestHost.FromFixtures("openrouter", "models", "key"))
        {
            var connection = await host.AddConnectionAsync(ProviderKind.OpenRouter);
            await host.Catalog().RefreshAsync(connection.Id, Ct);
            var balance = connection.Balance.ShouldNotBeNull();
            (balance.LimitUsd, balance.UsedUsd, balance.RemainingUsd, balance.IsFreeTier).ShouldBe((20m, 7.6m, 12.4m, (bool?)false));
            host.Http.Requests.Last().Uri.AbsolutePath.ShouldBe("/api/v1/key");
        }

        // Without the key endpoint the refresh still succeeds and stores no balance.
        await using (var host = ProviderTestHost.FromFixtures("openrouter", "models"))
        {
            var connection = await host.AddConnectionAsync(ProviderKind.OpenRouter);
            (await host.Catalog().RefreshAsync(connection.Id, Ct)).Added.ShouldBeGreaterThan(0);
            connection.Balance.ShouldBeNull();
        }
    }

    [Fact]
    public void An_openrouter_key_without_a_limit_has_no_limit_or_remainder()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""{"data":{"limit":null,"limit_remaining":null,"usage":7.6,"is_free_tier":true}}""");
        var balance = Otomo.Providers.Adapters.OpenRouterAdapter.ParseBalance(document.RootElement, DateTimeOffset.UnixEpoch).ShouldNotBeNull();
        (balance.LimitUsd, balance.RemainingUsd, balance.UsedUsd, balance.IsFreeTier).ShouldBe(((decimal?)null, (decimal?)null, 7.6m, (bool?)true));
        using var empty = System.Text.Json.JsonDocument.Parse("{}");
        Otomo.Providers.Adapters.OpenRouterAdapter.ParseBalance(empty.RootElement, DateTimeOffset.UnixEpoch).ShouldBeNull();
    }

    [Fact]
    public async Task Ollama_discovery_asks_each_model_for_its_capabilities()
    {
        await using var host = ProviderTestHost.FromFixtures("ollama", "models");
        var connection = await host.AddConnectionAsync(ProviderKind.Ollama, "http://localhost:11434", apiKey: null);

        await host.Catalog().RefreshAsync(connection.Id, Ct);

        var llama = host.Store.Models.Single(m => m.ModelId == "llama3.2:3b");
        llama.ContextWindow.ShouldBe(131_072);
        llama.SupportsTools.ShouldBeTrue();
        llama.IsEmbedding.ShouldBeFalse();
        llama.InputPricePerMTokMicroUsd.ShouldBe(0);
        var embed = host.Store.Models.Single(m => m.ModelId == "nomic-embed-text:latest");
        embed.IsEmbedding.ShouldBeTrue();
        embed.EmbeddingDimensions.ShouldBe(768);
        host.Http.Requests.Where(r => r.Uri.AbsolutePath == "/api/show").Select(r => r.Json!["model"]!.GetValue<string>())
            .ShouldBe(["llama3.2:3b", "nomic-embed-text:latest"]);
    }

    [Fact]
    public async Task Discovery_errors_are_classified()
    {
        await using var host = ProviderTestHost.Create();
        host.Http.Add("GET", "/v1/models", new System.Text.Json.Nodes.JsonObject
        {
            ["status"] = 401,
            ["body"] = new System.Text.Json.Nodes.JsonObject { ["error"] = new System.Text.Json.Nodes.JsonObject { ["message"] = "Incorrect API key provided" } },
        });
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);

        var error = await Should.ThrowAsync<ModelCallException>(() => host.Catalog().RefreshAsync(connection.Id, Ct));

        error.Kind.ShouldBe(ModelCallErrorKind.AuthFailed);
        error.Message.ShouldNotContain("sk-test");
    }

    [Fact]
    public async Task Query_filters_by_capability_and_visibility()
    {
        await using var host = ProviderTestHost.Create();
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "chat", SupportsTools = true });
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "embed", IsEmbedding = true });
        host.Store.Models.Add(new ModelInfo { ConnectionId = connection.Id, ModelId = "hidden", SupportsTools = true, Hidden = true });
        var catalog = host.Catalog();

        (await catalog.ListAsync(new ModelQuery(Capability: ModelCapability.Tools), Ct)).Select(m => m.ModelId).ShouldBe(["chat"]);
        (await catalog.ListAsync(new ModelQuery(Capability: ModelCapability.Embedding), Ct)).Select(m => m.ModelId).ShouldBe(["embed"]);
        (await catalog.ListAsync(new ModelQuery(IncludeHidden: true), Ct)).Count.ShouldBe(3);
        (await catalog.GetAsync(new ModelRef(connection.Id, "hidden"), Ct)).ShouldNotBeNull();
    }
}
