using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Providers;

/// <summary>
/// The one way to get a ready-to-use model client (spec 04 §5.1). Clients carry telemetry, usage metering and retries.
/// </summary>
public interface IModelClientFactory
{
    /// <summary>Chat client for a model with the standard pipeline (§6.2). Never auto-invokes functions (D3).</summary>
    ValueTask<IChatClient> GetChatClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct);

    ValueTask<IEmbeddingGenerator<string, Embedding<float>>> GetEmbeddingGeneratorAsync(
        ModelRef model, ModelCallContext context, CancellationToken ct);

    /// <summary>Drops cached clients of a connection (after it was updated, disabled or deleted).</summary>
    void Evict(Guid connectionId);

    /// <summary>
    /// Transcription client for a model with telemetry and usage metering (spec 29 §5.3); no retries. Throws
    /// <c>speech_not_supported</c> when the connection's kind has no transcription.
    /// </summary>
    ValueTask<ISpeechToTextClient> GetSpeechToTextClientAsync(ModelRef model, ModelCallContext context, CancellationToken ct) =>
        throw SpeechSupport.NotSupported("This model client factory");
}

/// <summary>Which provider kinds offer transcription (spec 29 §5.3).</summary>
public static class SpeechSupport
{
    public static bool Offers(ProviderKind kind) => kind is ProviderKind.OpenAI or ProviderKind.OpenAICompatible or ProviderKind.Fake;

    public static OtomoException NotSupported(string name) =>
        OtomoException.Validation("speech_not_supported", $"{name} does not offer speech to text.");
}

/// <summary>Why a model call is made and on whose behalf; recorded on each usage record.</summary>
public sealed record ModelCallContext(
    ModelPurpose Purpose,
    Guid? AgentId = null,
    Guid? RunId = null,
    Guid? StepId = null);

public interface IModelCatalog
{
    /// <summary>Models of enabled connections, filtered by connection, capability and visibility.</summary>
    Task<IReadOnlyList<ModelInfo>> ListAsync(ModelQuery query, CancellationToken ct);

    /// <summary>The stored model, or null when the connection does not offer it.</summary>
    Task<ModelInfo?> GetAsync(ModelRef model, CancellationToken ct);

    /// <summary>Discovers the connection's models and merges them with the known-models catalog (§4).</summary>
    Task<RefreshResult> RefreshAsync(Guid connectionId, CancellationToken ct);
}

public enum ModelCapability { Tools, Vision, Reasoning, Embedding }

public sealed record ModelQuery(Guid? ConnectionId = null, ModelCapability? Capability = null, bool IncludeHidden = false);

public sealed record RefreshResult(int Added, int Updated, int Removed);

/// <summary>One adapter per <see cref="ProviderKind"/> (spec 04 §5.2).</summary>
public interface IProviderAdapter
{
    ProviderKind Kind { get; }

    IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId);

    /// <summary>Null when the provider has no embeddings.</summary>
    IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(ProviderConnection connection, string apiKey, string modelId);

    Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct);

    /// <summary>Maps an SDK or HTTP exception to a <see cref="ModelCallException"/> (spec 04 §6.3).</summary>
    ModelCallException Classify(Exception exception);

    /// <summary>Null when the provider has no transcription (spec 29 §5.3).</summary>
    ISpeechToTextClient? CreateSpeechToTextClient(ProviderConnection connection, string apiKey, string modelId) => null;

    /// <summary>Inputs per embedding call (spec 04 §6.2).</summary>
    int EmbeddingBatchSize => 96;

    /// <summary>The API key's credit where the provider documents an endpoint for it (spec 28 §6.10); null otherwise.</summary>
    Task<ProviderBalance?> ReadBalanceAsync(ProviderConnection connection, string apiKey, DateTimeOffset now, CancellationToken ct) =>
        Task.FromResult<ProviderBalance?>(null);
}

/// <summary>What discovery learned about a model; null fields are unknown and filled from the catalog.</summary>
public sealed record DiscoveredModel(string ModelId)
{
    public string? DisplayName { get; init; }
    public int? ContextWindow { get; init; }
    public int? MaxOutputTokens { get; init; }
    public bool? SupportsTools { get; init; }
    public bool? SupportsVision { get; init; }
    public bool? SupportsReasoning { get; init; }
    public bool? IsEmbedding { get; init; }
    public int? EmbeddingDimensions { get; init; }
    public decimal? InputPricePerMTokUsd { get; init; }
    public decimal? OutputPricePerMTokUsd { get; init; }
    public decimal? CachedInputPricePerMTokUsd { get; init; }
}

/// <summary>
/// Data access for the providers area. Implemented by the server on top of <c>OtomoDbContext</c>
/// (this project may only reference <c>Otomo.Core</c>, spec 00 §3). Scoped.
/// </summary>
public interface IProviderStore
{
    Task<ProviderConnection?> GetConnectionAsync(Guid connectionId, CancellationToken ct);

    /// <summary>Enabled connections of the current workspace; for the daily refresh.</summary>
    Task<IReadOnlyList<ProviderConnection>> ListEnabledConnectionsAsync(CancellationToken ct);

    Task<IReadOnlyList<ModelInfo>> ListModelsAsync(ModelQuery query, CancellationToken ct);

    Task<ModelInfo?> GetModelAsync(ModelRef model, CancellationToken ct);

    /// <summary>Inserts new rows and updates existing ones (matched by connection and model ID).</summary>
    Task SaveModelsAsync(Guid connectionId, IReadOnlyCollection<ModelInfo> models, CancellationToken ct);

    Task AddUsageAsync(UsageRecord record, CancellationToken ct);

    /// <summary>Stores a balance read (spec 28 §6.10) without changing the connection's ETag.</summary>
    Task SaveBalanceAsync(Guid connectionId, ProviderBalance balance, CancellationToken ct);
}

/// <summary>Filters shared by the stores (spec 04 §5.3 <c>capability</c>, <c>includeHidden</c>).</summary>
public static class ModelQueryFilter
{
    public static IQueryable<ModelInfo> Apply(IQueryable<ModelInfo> models, ModelQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.ConnectionId is { } connectionId)
        {
            models = models.Where(m => m.ConnectionId == connectionId);
        }
        if (!query.IncludeHidden)
        {
            models = models.Where(m => !m.Hidden);
        }
        return query.Capability switch
        {
            ModelCapability.Tools => models.Where(m => m.SupportsTools && !m.IsEmbedding),
            ModelCapability.Vision => models.Where(m => m.SupportsVision && !m.IsEmbedding),
            ModelCapability.Reasoning => models.Where(m => m.SupportsReasoning && !m.IsEmbedding),
            ModelCapability.Embedding => models.Where(m => m.IsEmbedding),
            _ => models,
        };
    }
}
