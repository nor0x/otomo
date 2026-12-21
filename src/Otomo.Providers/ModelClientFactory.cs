using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Catalog;
using Otomo.Providers.Pipeline;

namespace Otomo.Providers;

/// <summary>
/// Builds and caches model clients per (connection, model) (spec 04 §5.1, §6.1, §6.2). The API key is revealed only
/// when a client is built. A cached client is rebuilt when its connection changed (concurrency stamp) and dropped by
/// <see cref="Evict"/>. Singleton.
/// </summary>
public sealed class ModelClientFactory(
    IServiceScopeFactory scopes,
    ProviderAdapters adapters,
    UsageRecorder recorder,
    KnownModels known,
    IOptions<ProviderOptions> options,
    RetryDelay retryDelay,
    ILoggerFactory loggers) : IModelClientFactory
{
    public const string ActivitySourceName = "Otomo.Models";

    private readonly ConcurrentDictionary<(Guid ConnectionId, string ModelId), Cached<IChatClient>> _chat = new();
    private readonly ConcurrentDictionary<(Guid ConnectionId, string ModelId), Cached<IEmbeddingGenerator<string, Embedding<float>>>> _embeddings = new();
    private readonly ConcurrentDictionary<(Guid ConnectionId, string ModelId), Cached<SpeechPipeline>> _speech = new();

    public async ValueTask<IChatClient> GetChatClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        var client = await GetOrBuildAsync(_chat, model, BuildChat, ct);
        return new ModelCallContextChatClient(client, context);
    }

    public async ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(ModelRef model, ModelCallContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        var generator = await GetOrBuildAsync(_embeddings, model, BuildEmbeddings, ct);
        return new ModelCallContextEmbeddingGenerator(generator, context);
    }

    public async ValueTask<ISpeechToTextClient> GetSpeechToTextClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(context);
        var pipeline = await GetOrBuildAsync(_speech, model, BuildSpeech, ct);
        return new MeteredSpeechToTextClient(pipeline.Client, recorder, pipeline.Connection, model.ModelId, context, pipeline.Classify);
    }

    public void Evict(Guid connectionId)
    {
        foreach (var key in _chat.Keys.Where(k => k.ConnectionId == connectionId))
        {
            _chat.TryRemove(key, out _);
        }
        foreach (var key in _embeddings.Keys.Where(k => k.ConnectionId == connectionId))
        {
            _embeddings.TryRemove(key, out _);
        }
        foreach (var key in _speech.Keys.Where(k => k.ConnectionId == connectionId))
        {
            _speech.TryRemove(key, out _);
        }
    }

    private async Task<T> GetOrBuildAsync<T>(
        ConcurrentDictionary<(Guid, string), Cached<T>> cache, ModelRef model,
        Func<ProviderConnection, string, ModelInfo?, string, T> build, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IProviderStore>();
        var connection = await store.GetConnectionAsync(model.ConnectionId, ct)
            ?? throw OtomoException.NotFound("provider_not_found", "The model's provider connection does not exist.");
        if (!connection.Enabled)
        {
            throw OtomoException.Conflict("provider_disabled", $"The provider connection {connection.Name} is disabled.");
        }
        var key = (connection.Id, model.ModelId);
        if (cache.TryGetValue(key, out var cached) && cached.Stamp == connection.ConcurrencyStamp)
        {
            return cached.Value;
        }
        var info = await store.GetModelAsync(model, ct);
        var apiKey = await scope.ServiceProvider.GetRequiredService<ProviderSecrets>().RevealApiKeyAsync(connection, ct);
        var value = build(connection, model.ModelId, info, apiKey);
        cache[key] = new Cached<T>(connection.ConcurrencyStamp, value);
        return value;
    }

    private IChatClient BuildChat(ProviderConnection connection, string modelId, ModelInfo? info, string apiKey)
    {
        var adapter = adapters.Get(connection.Kind);
        var supportsReasoning = info?.SupportsReasoning ?? known.Match(connection.Kind, modelId)?.SupportsReasoning ?? false;
        var retry = RetrySettings.From(options.Value, retryDelay);
        // Outermost first (spec 04 §6.2). No FunctionInvokingChatClient (D3).
        return new ChatClientBuilder(adapter.CreateChatClient(connection, apiKey, modelId))
            .UseOpenTelemetry(loggers, ActivitySourceName, c => c.EnableSensitiveData = options.Value.CaptureContent)
            .Use(inner => new UsageMeteringChatClient(inner, recorder, connection, modelId))
            .Use(inner => new RetryingChatClient(inner, adapter.Classify, retry))
            .Use(inner => new ReasoningGuardChatClient(inner, supportsReasoning))
            .Build();
    }

    private IEmbeddingGenerator<string, Embedding<float>> BuildEmbeddings(ProviderConnection connection, string modelId, ModelInfo? info, string apiKey)
    {
        var adapter = adapters.Get(connection.Kind);
        var generator = adapter.CreateEmbeddingGenerator(connection, apiKey, modelId)
            ?? throw OtomoException.Validation("embeddings_not_supported", $"{connection.Name} does not offer embeddings.");
        var batchSize = options.Value.EmbeddingBatchSize.TryGetValue(connection.Kind.ToString(), out var configured) && configured > 0
            ? configured
            : adapter.EmbeddingBatchSize;
        var retry = RetrySettings.From(options.Value, retryDelay);
        return new EmbeddingGeneratorBuilder<string, Embedding<float>>(generator)
            .UseOpenTelemetry(loggers, ActivitySourceName, g => g.EnableSensitiveData = options.Value.CaptureContent)
            .Use(inner => new BatchingEmbeddingGenerator(inner, batchSize))
            .Use(inner => new UsageMeteringEmbeddingGenerator(inner, recorder, connection, modelId))
            .Use(inner => new RetryingEmbeddingGenerator(inner, adapter.Classify, retry))
            .Build();
    }

    /// <summary>Telemetry around the adapter's client (spec 29 §5.3); metering wraps it per call, there are no retries.</summary>
    private SpeechPipeline BuildSpeech(ProviderConnection connection, string modelId, ModelInfo? info, string apiKey)
    {
        var adapter = adapters.Get(connection.Kind);
        var client = adapter.CreateSpeechToTextClient(connection, apiKey, modelId) ?? throw SpeechSupport.NotSupported(connection.Name);
        var pipeline = new SpeechToTextClientBuilder(client)
            .UseOpenTelemetry(loggers, ActivitySourceName, c => c.EnableSensitiveData = options.Value.CaptureContent)
            .Build();
        return new SpeechPipeline(pipeline, connection, adapter.Classify);
    }

    private sealed record Cached<T>(int Stamp, T Value);

    private sealed record SpeechPipeline(ISpeechToTextClient Client, ProviderConnection Connection, Func<Exception, ModelCallException> Classify);
}
