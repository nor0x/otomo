using Otomo.Core;
using Shouldly;

namespace Otomo.Providers.Tests;

/// <summary>MP-02: embedding generators with batching.</summary>
public sealed class EmbeddingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpenAI_embeddings_are_batched_and_metered_per_call()
    {
        await using var host = ProviderTestHost.Create(
            TestKit.ReplayHttpMessageHandler.FromFixtures("openai", "embeddings"),
            new() { ["Otomo:Providers:EmbeddingBatchSize:OpenAI"] = "2" });
        var connection = await host.AddConnectionAsync(ProviderKind.OpenAI);
        host.AddModel(connection.Id, "text-embedding-3-small", inputPrice: 20_000, outputPrice: 0);
        var generator = await host.Factory.GetEmbeddingGeneratorAsync(
            new ModelRef(connection.Id, "text-embedding-3-small"), new ModelCallContext(ModelPurpose.Embedding), Ct);

        var result = await generator.GenerateAsync(["one", "two", "three"], cancellationToken: Ct);

        result.Count.ShouldBe(3);
        result[2].Vector.ToArray().ShouldBe([0.7f, 0.8f, 0.9f]);
        result.Usage!.InputTokenCount.ShouldBe(12);
        var requests = host.Http.Requests.Where(r => r.Uri.AbsolutePath == "/v1/embeddings").ToList();
        requests.Count.ShouldBe(2);
        requests[0].Json!["input"]!.AsArray().Count.ShouldBe(2);
        requests[1].Json!["input"]!.AsArray().Count.ShouldBe(1);
        host.Store.Usage.Count.ShouldBe(2);
        host.Store.Usage.ShouldAllBe(u => u.Purpose == ModelPurpose.Embedding);
    }

    [Fact]
    public async Task Default_batch_size_is_96()
    {
        await using var host = ProviderTestHost.Create();
        host.Adapter(ProviderKind.OpenAI).EmbeddingBatchSize.ShouldBe(96);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAICompatible, "openai-compatible", "http://localhost:1234/v1", "nomic-embed-text-v1.5", "/v1/embeddings")]
    [InlineData(ProviderKind.Ollama, "ollama", "http://localhost:11434", "nomic-embed-text", "/v1/embeddings")]
    [InlineData(ProviderKind.OpenRouter, "openrouter", null, "openai/text-embedding-3-small", "/api/v1/embeddings")]
    public async Task Other_kinds_offer_openai_style_embeddings(ProviderKind kind, string fixtureKind, string? baseUrl, string modelId, string path)
    {
        await using var host = ProviderTestHost.FromFixtures(fixtureKind, "embeddings");
        var connection = await host.AddConnectionAsync(kind, baseUrl);
        var generator = await host.Factory.GetEmbeddingGeneratorAsync(new ModelRef(connection.Id, modelId), new ModelCallContext(ModelPurpose.Embedding), Ct);

        var result = await generator.GenerateAsync(["hello"], cancellationToken: Ct);

        result.ShouldHaveSingleItem().Vector.Length.ShouldBeGreaterThan(0);
        host.Http.Single(path).Json!["model"]!.GetValue<string>().ShouldBe(modelId);
    }

    [Fact]
    public async Task Anthropic_has_no_embeddings()
    {
        await using var host = ProviderTestHost.Create();
        var connection = await host.AddConnectionAsync(ProviderKind.Anthropic);
        var error = await Should.ThrowAsync<OtomoException>(async () =>
            await host.Factory.GetEmbeddingGeneratorAsync(new ModelRef(connection.Id, "claude-x"), new ModelCallContext(ModelPurpose.Embedding), Ct));
        error.ErrorCode.ShouldBe("embeddings_not_supported");
    }
}
