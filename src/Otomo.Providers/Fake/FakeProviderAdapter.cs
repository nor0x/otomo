using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Adapters;

namespace Otomo.Providers.Fake;

/// <summary>
/// Test-only provider kind <c>Fake</c> (spec 04 §10). Registered only when <c>Otomo:Testing:EnableFakeProvider</c> is
/// true. Its models are the scripts in <c>Otomo:Testing:FakeScriptsDir</c> (<c>&lt;model&gt;.json</c>), plus <c>echo</c>
/// and the embedding model <c>embed</c>.
/// </summary>
public sealed class FakeProviderAdapter(IOptions<ProviderOptions> options, TimeProvider time) : IProviderAdapter
{
    public const string EchoModel = "echo";
    public const string EmbeddingModel = "embed";

    public ProviderKind Kind => ProviderKind.Fake;

    public IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId)
    {
        if (modelId == EchoModel)
        {
            return new EchoChatClient(modelId, time);
        }
        var path = ScriptPath(modelId) ?? throw new ModelCallException(ModelCallErrorKind.InvalidRequest, $"The fake provider has no script named {modelId}.");
        return new ScriptedChatClient(ChatScript.Parse(File.ReadAllText(path)), modelId, time);
    }

    public IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(ProviderConnection connection, string apiKey, string modelId) =>
        new FakeEmbeddingGenerator();

    public Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        var models = new List<DiscoveredModel>
        {
            new(EchoModel) { DisplayName = "Echo", SupportsTools = true, ContextWindow = 100_000, InputPricePerMTokUsd = 1, OutputPricePerMTokUsd = 2, CachedInputPricePerMTokUsd = 0.1m },
            new(EmbeddingModel) { DisplayName = "Fake embeddings", IsEmbedding = true, EmbeddingDimensions = FakeEmbeddingGenerator.Dimensions, InputPricePerMTokUsd = 0, OutputPricePerMTokUsd = 0 },
        };
        if (options.Value.FakeScriptsDir is { } dir && Directory.Exists(dir))
        {
            models.AddRange(Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal).Select(file => new DiscoveredModel(Path.GetFileNameWithoutExtension(file))
            {
                SupportsTools = true,
                SupportsReasoning = true,
                ContextWindow = 100_000,
                InputPricePerMTokUsd = 1,
                OutputPricePerMTokUsd = 2,
                CachedInputPricePerMTokUsd = 0.1m,
            }));
        }
        return Task.FromResult<IReadOnlyList<DiscoveredModel>>(models);
    }

    public ModelCallException Classify(Exception exception) => ModelErrorClassifier.Classify(exception, "The fake provider");

    /// <summary>Any model transcribes to <c>Otomo:Testing:FakeTranscript</c> or <see cref="FakeSpeechToTextClient.DefaultTranscript"/>.</summary>
    public ISpeechToTextClient? CreateSpeechToTextClient(ProviderConnection connection, string apiKey, string modelId) =>
        new FakeSpeechToTextClient(modelId, options.Value.FakeTranscript ?? FakeSpeechToTextClient.DefaultTranscript);

    private string? ScriptPath(string modelId)
    {
        if (options.Value.FakeScriptsDir is not { } dir || modelId.IndexOfAny(['/', '\\', '.']) >= 0)
        {
            return null;
        }
        var path = Path.Combine(dir, modelId + ".json");
        return File.Exists(path) ? path : null;
    }
}
