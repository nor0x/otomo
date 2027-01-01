using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenAI;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Http;
using Otomo.Providers.Pipeline;

namespace Otomo.Providers.Adapters;

/// <summary>Shared setup for adapters built on the OpenAI SDK.</summary>
public abstract class OpenAISdkAdapter(ProviderHttpClients http) : IProviderAdapter
{
    /// <summary>Local servers often need no key, but the SDK insists on one.</summary>
    private const string NoKey = "no-key";

    public abstract ProviderKind Kind { get; }

    protected ProviderHttpClients Http { get; } = http;

    /// <summary>The OpenAI-style API root, e.g. <c>https://api.openai.com/v1</c>.</summary>
    protected abstract Uri ApiBase(ProviderConnection connection);

    public abstract IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId);

    public virtual IEmbeddingGenerator<string, Embedding<float>>? CreateEmbeddingGenerator(ProviderConnection connection, string apiKey, string modelId) =>
        CreateOpenAIClient(connection, apiKey).GetEmbeddingClient(modelId).AsIEmbeddingGenerator();

    public abstract Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct);

    /// <summary><c>/audio/transcriptions</c> (spec 29 §5.3); only kinds that offer it override this.</summary>
    public virtual ISpeechToTextClient? CreateSpeechToTextClient(ProviderConnection connection, string apiKey, string modelId) => null;

    protected ISpeechToTextClient CreateAudioClient(ProviderConnection connection, string apiKey, string modelId) =>
        CreateOpenAIClient(connection, apiKey).GetAudioClient(modelId).AsISpeechToTextClient();

    public ModelCallException Classify(Exception exception) => ModelErrorClassifier.Classify(exception, ProviderNames.Of(Kind));

    protected virtual HttpClient CreateHttpClient(ProviderConnection connection) => Http.Create(connection);

    /// <summary>An SDK client on our HTTP pipeline, with the SDK's own retries off (ours run outside, spec 04 §6.2).</summary>
    protected OpenAIClient CreateOpenAIClient(ProviderConnection connection, string apiKey)
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = ApiBase(connection),
            Transport = new HttpClientPipelineTransport(CreateHttpClient(connection)),
            RetryPolicy = new ClientRetryPolicy(0),
            NetworkTimeout = Http.Timeout,
        };
        ConfigureClientOptions(options);
        return new OpenAIClient(new ApiKeyCredential(string.IsNullOrEmpty(apiKey) ? NoKey : apiKey), options);
    }

    /// <summary>Lets an adapter add SDK pipeline policies, such as Mistral's request policy (spec 33 §6.1).</summary>
    protected virtual void ConfigureClientOptions(OpenAIClientOptions options) { }

    /// <summary>GET with the bearer key, for discovery.</summary>
    protected async Task<JsonDocument> GetJsonAsync(ProviderConnection connection, string apiKey, Uri uri, CancellationToken ct)
    {
        using var client = CreateHttpClient(connection);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrEmpty(apiKey))
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        }
        return await client.SendForJsonAsync(request, ct);
    }

    protected static Uri Combine(Uri baseUri, string relative) => new(baseUri.ToString().TrimEnd('/') + "/" + relative.TrimStart('/'));

    protected static Uri RequireBaseUrl(ProviderConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.IsNullOrWhiteSpace(connection.BaseUrl) || !Uri.TryCreate(connection.BaseUrl.TrimEnd('/'), UriKind.Absolute, out var uri))
        {
            throw OtomoException.Validation("base_url_required", $"{ProviderNames.Of(connection.Kind)} connections need a base URL.");
        }
        return uri;
    }

    /// <summary>Reads the <c>data[].id</c> list of an OpenAI-style <c>/models</c> response.</summary>
    protected static IEnumerable<string> ModelIds(JsonDocument document) =>
        document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data.EnumerateArray().Select(m => m.GetStringOrNull("id")).OfType<string>()
            : [];
}

/// <summary>OpenAI: the Responses API (so reasoning models work fully) and <c>text-embedding-3-*</c>.</summary>
public sealed class OpenAIAdapter(ProviderHttpClients http) : OpenAISdkAdapter(http)
{
    private static readonly Uri DefaultBase = new("https://api.openai.com/v1");

    /// <summary>Families listed by <c>/v1/models</c> that are not chat or embedding models.</summary>
    private static readonly string[] Excluded =
        ["audio", "realtime", "tts", "transcribe", "whisper", "dall-e", "image", "moderation", "search", "davinci", "babbage", "sora", "computer-use"];

    public override ProviderKind Kind => ProviderKind.OpenAI;

    protected override Uri ApiBase(ProviderConnection connection) =>
        string.IsNullOrWhiteSpace(connection.BaseUrl) ? DefaultBase : RequireBaseUrl(connection);

#pragma warning disable OPENAI001 // The Responses API client is marked experimental; spec 04 §5.2 requires it for reasoning models.
    public override IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId) =>
        CreateOpenAIClient(connection, apiKey).GetResponsesClient().AsIChatClient(modelId);
#pragma warning restore OPENAI001

    public override ISpeechToTextClient? CreateSpeechToTextClient(ProviderConnection connection, string apiKey, string modelId) =>
        CreateAudioClient(connection, apiKey, modelId);

    public override async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        using var document = await GetJsonAsync(connection, apiKey, Combine(ApiBase(connection), "models"), ct);
        return ModelIds(document)
            .Where(IsChatOrEmbedding)
            .Select(id => new DiscoveredModel(id) { IsEmbedding = id.StartsWith("text-embedding", StringComparison.Ordinal) })
            .ToList();
    }

    private static bool IsChatOrEmbedding(string id) =>
        (id.StartsWith("gpt-", StringComparison.Ordinal) || id.StartsWith("chatgpt-", StringComparison.Ordinal)
            || id.StartsWith("text-embedding", StringComparison.Ordinal) || id.StartsWith("codex", StringComparison.Ordinal)
            || (id.Length > 1 && id[0] == 'o' && char.IsAsciiDigit(id[1])))
        && !Excluded.Any(id.Contains);
}

/// <summary>Any server with an OpenAI Chat Completions API: LM Studio, vLLM, llama.cpp server, LiteLLM, ...</summary>
public sealed class OpenAICompatibleAdapter(ProviderHttpClients http) : OpenAISdkAdapter(http)
{
    public override ProviderKind Kind => ProviderKind.OpenAICompatible;

    protected override Uri ApiBase(ProviderConnection connection) => RequireBaseUrl(connection);

    public override IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId) =>
        CreateOpenAIClient(connection, apiKey).GetChatClient(modelId).AsIChatClient();

    public override ISpeechToTextClient? CreateSpeechToTextClient(ProviderConnection connection, string apiKey, string modelId) =>
        CreateAudioClient(connection, apiKey, modelId);

    public override async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        using var document = await GetJsonAsync(connection, apiKey, Combine(ApiBase(connection), "models"), ct);
        return ModelIds(document)
            .Select(id => new DiscoveredModel(id) { IsEmbedding = id.Contains("embed", StringComparison.OrdinalIgnoreCase) })
            .ToList();
    }
}

/// <summary>OpenRouter: Chat Completions on <c>https://openrouter.ai/api/v1</c> with its attribution headers.</summary>
public sealed class OpenRouterAdapter(ProviderHttpClients http, IOptions<ProviderOptions> options) : OpenAISdkAdapter(http), IProviderAdapter
{
    private static readonly Uri DefaultBase = new("https://openrouter.ai/api/v1");

    public override ProviderKind Kind => ProviderKind.OpenRouter;

    protected override Uri ApiBase(ProviderConnection connection) =>
        string.IsNullOrWhiteSpace(connection.BaseUrl) ? DefaultBase : RequireBaseUrl(connection);

    protected override HttpClient CreateHttpClient(ProviderConnection connection)
    {
        var client = base.CreateHttpClient(connection);
        var referer = string.IsNullOrWhiteSpace(options.Value.PublicBaseUrl) ? "https://otomo.local" : options.Value.PublicBaseUrl;
        client.DefaultRequestHeaders.TryAddWithoutValidation("HTTP-Referer", referer);
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Title", "otomo");
        return client;
    }

    public override IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId) =>
        new OpenRouterReasoningChatClient(CreateOpenAIClient(connection, apiKey).GetChatClient(modelId).AsIChatClient());

    public override async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        using var document = await GetJsonAsync(connection, apiKey, Combine(ApiBase(connection), "models"), ct);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var models = new List<DiscoveredModel>();
        foreach (var model in data.EnumerateArray())
        {
            if (model.GetStringOrNull("id") is not { } id)
            {
                continue;
            }
            var parameters = StringArray(model, "supported_parameters");
            var architecture = model.TryGetProperty("architecture", out var a) ? a : default;
            var inputs = StringArray(architecture, "input_modalities");
            var outputs = StringArray(architecture, "output_modalities");
            var pricing = model.TryGetProperty("pricing", out var p) ? p : default;
            var topProvider = model.TryGetProperty("top_provider", out var t) ? t : default;
            models.Add(new DiscoveredModel(id)
            {
                DisplayName = model.GetStringOrNull("name"),
                ContextWindow = model.GetIntOrNull("context_length"),
                MaxOutputTokens = topProvider.GetIntOrNull("max_completion_tokens"),
                SupportsTools = parameters.Contains("tools"),
                SupportsVision = inputs.Contains("image"),
                SupportsReasoning = parameters.Contains("reasoning") || parameters.Contains("include_reasoning"),
                IsEmbedding = outputs.Contains("embeddings"),
                InputPricePerMTokUsd = PerMillion(pricing, "prompt"),
                OutputPricePerMTokUsd = PerMillion(pricing, "completion"),
                CachedInputPricePerMTokUsd = PerMillion(pricing, "input_cache_read"),
            });
        }
        return models;
    }

    private static HashSet<string> StringArray(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

    /// <summary>
    /// <c>GET /key</c>: the key's own limit and spend in USD (<c>limit</c> and <c>limit_remaining</c> null for no limit).
    /// It is the key's credit, not the account's balance, which needs a management key.
    /// </summary>
    public async Task<ProviderBalance?> ReadBalanceAsync(ProviderConnection connection, string apiKey, DateTimeOffset now, CancellationToken ct)
    {
        using var document = await GetJsonAsync(connection, apiKey, Combine(ApiBase(connection), "key"), ct);
        return ParseBalance(document.RootElement, now);
    }

    public static ProviderBalance? ParseBalance(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        static decimal? Usd(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) && d >= 0 && d < 1_000_000_000m
                ? Math.Round(d, 6) : null;
        return new ProviderBalance
        {
            CheckedAt = now,
            LimitUsd = Usd(data, "limit"),
            UsedUsd = Usd(data, "usage"),
            RemainingUsd = Usd(data, "limit_remaining"),
            IsFreeTier = data.TryGetProperty("is_free_tier", out var free) && free.ValueKind is JsonValueKind.True or JsonValueKind.False ? free.GetBoolean() : null,
        };
    }

    /// <summary>OpenRouter prices are USD per token, as strings.</summary>
    private static decimal? PerMillion(JsonElement pricing, string property) =>
        pricing.GetStringOrNull(property) is { } text
        && decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var perToken)
        && perToken >= 0
            ? perToken * 1_000_000m
            : null;
}

/// <summary>Ollama: chat and embeddings through its OpenAI-compatible <c>/v1</c> API, discovery through its native API.</summary>
public sealed class OllamaAdapter(ProviderHttpClients http) : OpenAISdkAdapter(http)
{
    public override ProviderKind Kind => ProviderKind.Ollama;

    /// <summary>The native API root (users may paste the <c>/v1</c> URL).</summary>
    private static Uri NativeBase(ProviderConnection connection)
    {
        var uri = RequireBaseUrl(connection).ToString().TrimEnd('/');
        return new Uri(uri.EndsWith("/v1", StringComparison.Ordinal) ? uri[..^3] : uri);
    }

    protected override Uri ApiBase(ProviderConnection connection) => Combine(NativeBase(connection), "v1");

    public override IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId) =>
        CreateOpenAIClient(connection, apiKey).GetChatClient(modelId).AsIChatClient();

    public override async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        var root = NativeBase(connection);
        using var tags = await GetJsonAsync(connection, apiKey, Combine(root, "api/tags"), ct);
        var names = tags.RootElement.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(m => m.GetStringOrNull("name") ?? m.GetStringOrNull("model")).OfType<string>().ToList()
            : [];

        using var client = CreateHttpClient(connection);
        var models = new List<DiscoveredModel>();
        foreach (var name in names)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Combine(root, "api/show"))
            {
                Content = JsonContent.Create(new { model = name }),
            };
            using var show = await client.SendForJsonAsync(request, ct);
            var capabilities = show.RootElement.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array
                ? c.EnumerateArray().Select(e => e.GetString()).OfType<string>().ToHashSet(StringComparer.Ordinal)
                : [];
            int? contextLength = null, embeddingLength = null;
            if (show.RootElement.TryGetProperty("model_info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in info.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number))
                {
                    if (property.Name.EndsWith(".context_length", StringComparison.Ordinal))
                    {
                        contextLength = property.Value.GetInt32();
                    }
                    else if (property.Name.EndsWith(".embedding_length", StringComparison.Ordinal))
                    {
                        embeddingLength = property.Value.GetInt32();
                    }
                }
            }
            var isEmbedding = capabilities.Contains("embedding");
            models.Add(new DiscoveredModel(name)
            {
                ContextWindow = contextLength,
                SupportsTools = capabilities.Contains("tools"),
                SupportsVision = capabilities.Contains("vision"),
                SupportsReasoning = capabilities.Contains("thinking"),
                IsEmbedding = isEmbedding,
                EmbeddingDimensions = isEmbedding ? embeddingLength : null,
                // Local models cost nothing.
                InputPricePerMTokUsd = 0,
                OutputPricePerMTokUsd = 0,
                CachedInputPricePerMTokUsd = 0,
            });
        }
        return models;
    }
}

public static class ProviderNames
{
    public static string Of(ProviderKind kind) => kind switch
    {
        ProviderKind.OpenAI => "OpenAI",
        ProviderKind.Anthropic => "Anthropic",
        ProviderKind.OpenRouter => "OpenRouter",
        ProviderKind.OpenAICompatible => "The OpenAI-compatible server",
        ProviderKind.Ollama => "Ollama",
        ProviderKind.Mistral => "Mistral",
        _ => kind.ToString(),
    };
}
