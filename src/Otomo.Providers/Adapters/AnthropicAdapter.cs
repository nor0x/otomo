using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Microsoft.Extensions.AI;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Http;
using Otomo.Providers.Pipeline;

namespace Otomo.Providers.Adapters;

/// <summary>Anthropic through the official SDK's <c>IChatClient</c>, with prompt-caching breakpoints. No embeddings.</summary>
public sealed class AnthropicAdapter(ProviderHttpClients http) : IProviderAdapter
{
    public const string DefaultBaseUrl = "https://api.anthropic.com";
    public const string ApiVersion = "2023-06-01";

    /// <summary>
    /// Models from before adaptive thinking, which take extended thinking with a token budget instead
    /// (the SDK derives the budget from the reasoning effort).
    /// </summary>
    private static readonly string[] ExtendedThinkingPrefixes =
        ["claude-3", "claude-sonnet-4-0", "claude-sonnet-4-2025", "claude-opus-4-0", "claude-opus-4-2025", "claude-opus-4-1", "claude-sonnet-4-5", "claude-haiku-4-5", "claude-opus-4-5"];

    public ProviderKind Kind => ProviderKind.Anthropic;

    public IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId)
    {
        var client = new AnthropicClient(new ClientOptions
        {
            ApiKey = apiKey,
            BaseUrl = BaseUrl(connection),
            HttpClient = http.Create(connection),
            MaxRetries = 0, // ours run outside (spec 04 §6.2)
            Timeout = http.Timeout,
        });
        var thinking = ExtendedThinkingPrefixes.Any(p => modelId.StartsWith(p, StringComparison.Ordinal))
            ? AnthropicThinkingMode.Extended
            : AnthropicThinkingMode.Adaptive;
        return new AnthropicPromptCachingChatClient(client.AsIChatClient(modelId, defaultMaxOutputTokens: null, thinking));
    }

    public IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(ProviderConnection connection, string apiKey, string modelId) => null;

    public async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var client = http.Create(connection);
        var models = new List<DiscoveredModel>();
        string? afterId = null;
        do
        {
            var uri = $"{BaseUrl(connection)}/v1/models?limit=1000" + (afterId is null ? "" : "&after_id=" + Uri.EscapeDataString(afterId));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", ApiVersion);
            using var document = await client.SendForJsonAsync(request, ct);
            var root = document.RootElement;
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
            {
                foreach (var model in data.EnumerateArray())
                {
                    if (model.GetStringOrNull("id") is { } id)
                    {
                        models.Add(new DiscoveredModel(id)
                        {
                            DisplayName = model.GetStringOrNull("display_name"),
                            ContextWindow = model.GetIntOrNull("max_input_tokens"),
                            MaxOutputTokens = model.GetIntOrNull("max_tokens"),
                            IsEmbedding = false,
                        });
                    }
                }
            }
            afterId = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True ? root.GetStringOrNull("last_id") : null;
        }
        while (afterId is not null);
        return models;
    }

    public ModelCallException Classify(Exception exception) => ModelErrorClassifier.Classify(exception, "Anthropic");

    private static string BaseUrl(ProviderConnection connection) =>
        string.IsNullOrWhiteSpace(connection.BaseUrl) ? DefaultBaseUrl : connection.BaseUrl.TrimEnd('/');
}
