using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Catalog;
using Otomo.Providers.Http;

namespace Otomo.Providers.Adapters;

/// <summary>
/// <see cref="ProviderKind.Mistral"/> (spec 33 §5.1, §6.1, §6.3): Mistral's native Chat Completions and embeddings API
/// through the OpenAI SDK, with <see cref="MistralRequestPolicy"/> fixing the fields Mistral names differently or
/// rejects, <see cref="MistralChatClient"/> for reasoning (§6.2), and discovery from <c>/v1/models</c> capabilities.
/// An empty base URL means the global endpoint.
/// </summary>
public sealed class MistralAdapter(ProviderHttpClients http, TimeProvider time, KnownModels catalog) : OpenAISdkAdapter(http)
{
    /// <summary>Regional endpoints cost 10% more than the catalog's global prices (spec 33 §6.3).</summary>
    public const decimal RegionalPriceFactor = 1.1m;

    private static readonly TimeSpan EffortsTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan EffortsFailureTtl = TimeSpan.FromMinutes(10);

    /// <summary>A model's <c>reasoning_efforts</c> per API root and model, from <c>GET /models/{id}</c>.</summary>
    private readonly ConcurrentDictionary<(string Base, string Model), (IReadOnlyList<string> Efforts, DateTimeOffset Until)> _efforts = new();

    public const string GlobalBaseUrl = "https://api.mistral.ai/v1";
    public const string EuBaseUrl = "https://api.eu.mistral.ai/v1";
    public const string UsBaseUrl = "https://api.us.mistral.ai/v1";

    private static readonly Uri DefaultBase = new(GlobalBaseUrl);

    public override ProviderKind Kind => ProviderKind.Mistral;

    protected override Uri ApiBase(ProviderConnection connection) =>
        string.IsNullOrWhiteSpace(connection.BaseUrl) ? DefaultBase : RequireBaseUrl(connection);

    protected override void ConfigureClientOptions(OpenAIClientOptions options) =>
        options.AddPolicy(new MistralRequestPolicy(), PipelinePosition.PerCall);

    public override IChatClient CreateChatClient(ProviderConnection connection, string apiKey, string modelId) =>
        new MistralChatClient(CreateOpenAIClient(connection, apiKey).GetChatClient(modelId).AsIChatClient(),
            ct => ReasoningEffortsAsync(connection, apiKey, modelId, ct));

    public override async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        using var document = await GetJsonAsync(connection, apiKey, Combine(ApiBase(connection), "models"), ct);
        var models = ParseModels(document.RootElement, time.GetUtcNow());
        return IsRegional(ApiBase(connection)) ? models.Select(WithRegionalPrices).ToList() : models;
    }

    /// <summary>The EU and US endpoints (spec 33 §6.3).</summary>
    public static bool IsRegional(Uri apiBase)
    {
        ArgumentNullException.ThrowIfNull(apiBase);
        return apiBase.Host is "api.eu.mistral.ai" or "api.us.mistral.ai";
    }

    /// <summary>Discovered prices win over the catalog, so a regional connection gets the catalog's prices × 1.1 here.</summary>
    private DiscoveredModel WithRegionalPrices(DiscoveredModel model)
    {
        if (catalog.Match(ProviderKind.Mistral, model.ModelId) is not { } known)
        {
            return model;
        }
        static decimal? Regional(decimal? usd) => usd is { } value ? Math.Round(value * RegionalPriceFactor, 6) : null;
        return model with
        {
            InputPricePerMTokUsd = Regional(known.InputPricePerMTokUsd),
            OutputPricePerMTokUsd = Regional(known.OutputPricePerMTokUsd),
            CachedInputPricePerMTokUsd = Regional(known.CachedInputPricePerMTokUsd),
        };
    }

    /// <summary>
    /// The model's <c>reasoning_efforts</c>, cached for 12 hours (10 minutes after a failed lookup, which yields an
    /// empty list: the requested level is then sent as it is).
    /// </summary>
    private async Task<IReadOnlyList<string>> ReasoningEffortsAsync(ProviderConnection connection, string apiKey, string modelId, CancellationToken ct)
    {
        var apiBase = ApiBase(connection);
        var key = (apiBase.ToString(), modelId);
        var now = time.GetUtcNow();
        if (_efforts.TryGetValue(key, out var cached) && cached.Until > now)
        {
            return cached.Efforts;
        }
        IReadOnlyList<string> efforts;
        TimeSpan ttl;
        try
        {
            using var document = await GetJsonAsync(connection, apiKey, Combine(apiBase, "models/" + Uri.EscapeDataString(modelId)), ct);
            efforts = document.RootElement.TryGetProperty("reasoning_efforts", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : [];
            ttl = EffortsTtl;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            efforts = [];
            ttl = EffortsFailureTtl;
        }
        _efforts[key] = (efforts, now + ttl);
        return efforts;
    }

    /// <summary>Chat models (<c>completion_chat</c>) and embedding models; OCR, moderation, transcription and FIM-only models are left out.</summary>
    public static IReadOnlyList<DiscoveredModel> ParseModels(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var models = new List<DiscoveredModel>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in data.EnumerateArray())
        {
            if (model.GetStringOrNull("id") is not { } id || !seen.Add(id) || IsDeprecated(model, now))
            {
                continue;
            }
            var capabilities = model.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            var isEmbedding = Flag(capabilities, "embedding") || id.Contains("embed", StringComparison.OrdinalIgnoreCase);
            if (!isEmbedding && !Flag(capabilities, "completion_chat"))
            {
                continue;
            }
            var efforts = model.TryGetProperty("reasoning_efforts", out var e) && e.ValueKind == JsonValueKind.Array ? e.GetArrayLength() : 0;
            models.Add(new DiscoveredModel(id)
            {
                DisplayName = model.GetStringOrNull("name") is { Length: > 0 } name && name != id ? name : null,
                ContextWindow = model.GetIntOrNull("max_context_length"),
                IsEmbedding = isEmbedding,
                SupportsTools = isEmbedding ? false : Flag(capabilities, "function_calling"),
                SupportsVision = isEmbedding ? false : Flag(capabilities, "vision"),
                SupportsReasoning = isEmbedding ? false : Flag(capabilities, "reasoning") || efforts > 0,
            });
        }
        return models;
    }

    private static bool Flag(JsonElement capabilities, string name) =>
        capabilities.ValueKind == JsonValueKind.Object && capabilities.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>A model past its <c>deprecation</c> date is treated like one that vanished (spec 33 §6.3).</summary>
    private static bool IsDeprecated(JsonElement model, DateTimeOffset now) =>
        model.GetStringOrNull("deprecation") is { } text
        && DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var date)
        && date <= now;
}

/// <summary>
/// Rewrites OpenAI-shaped requests into Mistral's schema, which rejects unknown fields, and Mistral's answers into
/// what the OpenAI SDK parses (spec 33 §6.1). Runs per call on the SDK pipeline.
/// </summary>
public sealed class MistralRequestPolicy : PipelinePolicy
{
    /// <summary>Chat request fields Mistral has no equivalent for.</summary>
    private static readonly string[] DroppedChatFields = ["stream_options", "user", "store", "metadata", "service_tier", "logit_bias", "modalities", "audio", "prediction", "top_logprobs", "logprobs", "web_search_options", "verbosity"];

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(message);
        RewriteRequest(message);
        ProcessNext(message, pipeline, currentIndex);
        RewriteResponse(message);
    }

    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ArgumentNullException.ThrowIfNull(message);
        RewriteRequest(message);
        await ProcessNextAsync(message, pipeline, currentIndex);
        RewriteResponse(message);
    }

    private static bool IsChat(PipelineMessage message) =>
        message.Request.Uri?.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal) == true;

    private static bool IsEmbeddings(PipelineMessage message) =>
        message.Request.Uri?.AbsolutePath.EndsWith("/embeddings", StringComparison.Ordinal) == true;

    private static void RewriteRequest(PipelineMessage message)
    {
        if (message.Request.Content is not { } content || !(IsChat(message) || IsEmbeddings(message)))
        {
            return;
        }
        using var buffer = new MemoryStream();
        content.WriteTo(buffer, message.CancellationToken);
        if (JsonNode.Parse(buffer.ToArray()) is not JsonObject body)
        {
            return;
        }
        if (IsChat(message))
        {
            RewriteChatRequest(body);
        }
        else
        {
            RewriteEmbeddingsRequest(body);
        }
        message.Request.Content = BinaryContent.Create(BinaryData.FromString(body.ToJsonString()));
    }

    /// <summary>The field table of spec 33 §6.1.</summary>
    public static void RewriteChatRequest(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        foreach (var field in DroppedChatFields)
        {
            body.Remove(field);
        }
        Rename(body, "max_completion_tokens", "max_tokens");
        Rename(body, "seed", "random_seed");
        if (body["messages"] is JsonArray messages)
        {
            foreach (var item in messages.OfType<JsonObject>())
            {
                item.Remove("name");
                if (item["role"]?.GetValue<string>() == "developer")
                {
                    item["role"] = "system";
                }
            }
        }
    }

    public static void RewriteEmbeddingsRequest(JsonObject body)
    {
        ArgumentNullException.ThrowIfNull(body);
        body.Remove("user");
        body.Remove("encoding_format"); // Mistral answers with float arrays, which the SDK reads too
        Rename(body, "dimensions", "output_dimension");
    }

    private static void Rename(JsonObject body, string from, string to)
    {
        if (body.Remove(from, out var value))
        {
            body.Remove(to);
            body[to] = value;
        }
    }

    private static void RewriteResponse(PipelineMessage message)
    {
        if (!IsChat(message) || message.Response is not { IsError: false } response || response.ContentStream is null)
        {
            return;
        }
        if (message.BufferResponse)
        {
            var text = response.Content.ToString();
            var rewritten = RewriteChatJson(text);
            if (!ReferenceEquals(rewritten, text))
            {
                response.ContentStream = new MemoryStream(Encoding.UTF8.GetBytes(rewritten));
            }
        }
        else
        {
            response.ContentStream = new SseRewriteStream(response.ContentStream);
        }
    }

    /// <summary>The root property that carries a response's or chunk's thinking text to <see cref="MistralChatClient"/>.</summary>
    public const string ReasoningProperty = "otomo_reasoning";

    /// <summary>
    /// One chat completion or stream chunk: <c>finish_reason</c> <c>model_length</c> → <c>length</c>, <c>error</c> →
    /// <see cref="ModelCallException"/>; tool call <c>arguments</c> given as a JSON object → a string; <c>content</c>
    /// given as an array of chunks → its text, with the <c>thinking</c> chunks' text in <see cref="ReasoningProperty"/>
    /// (spec 33 §6.2). Returns the same instance when nothing changed.
    /// </summary>
    public static string RewriteChatJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!json.Contains("\"finish_reason\"", StringComparison.Ordinal) && !json.Contains("\"arguments\"", StringComparison.Ordinal)
            && !json.Contains("\"content\":[", StringComparison.Ordinal) && !json.Contains("\"content\": [", StringComparison.Ordinal))
        {
            return json;
        }
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return json;
        }
        if (root?["choices"] is not JsonArray choices)
        {
            return json;
        }
        var changed = false;
        var reasoning = new StringBuilder();
        foreach (var choice in choices.OfType<JsonObject>())
        {
            switch (choice["finish_reason"] is JsonValue reason && reason.TryGetValue<string>(out var value) ? value : null)
            {
                case "model_length":
                    choice["finish_reason"] = "length";
                    changed = true;
                    break;
                case "error":
                    throw new ModelCallException(ModelCallErrorKind.Unavailable, "Mistral ended the answer with an error.");
            }
            var message = choice["message"] as JsonObject ?? choice["delta"] as JsonObject;
            if (message?["content"] is JsonArray parts)
            {
                message["content"] = SplitContent(parts, reasoning);
                changed = true;
            }
            if (message?["tool_calls"] is JsonArray calls)
            {
                foreach (var function in calls.OfType<JsonObject>().Select(c => c["function"]).OfType<JsonObject>())
                {
                    if (function["arguments"] is JsonObject arguments)
                    {
                        function["arguments"] = arguments.ToJsonString();
                        changed = true;
                    }
                }
            }
        }
        if (reasoning.Length > 0)
        {
            root[ReasoningProperty] = reasoning.ToString();
        }
        return changed ? root.ToJsonString() : json;
    }

    /// <summary>
    /// <c>[{"type":"thinking","thinking":[{"type":"text","text":…}]},{"type":"text","text":…}]</c> → the text chunks
    /// joined; the thinking text goes to <paramref name="reasoning"/>. Other chunk types carry no text.
    /// </summary>
    private static string SplitContent(JsonArray parts, StringBuilder reasoning)
    {
        var text = new StringBuilder();
        foreach (var part in parts.OfType<JsonObject>())
        {
            switch (part["type"] is JsonValue type && type.TryGetValue<string>(out var value) ? value : null)
            {
                case "text":
                    text.Append(TextOf(part));
                    break;
                case "thinking" when part["thinking"] is JsonArray thinking:
                    foreach (var item in thinking.OfType<JsonObject>())
                    {
                        reasoning.Append(TextOf(item));
                    }
                    break;
                case "thinking":
                    reasoning.Append(part["thinking"] is JsonValue plain && plain.TryGetValue<string>(out var t) ? t : "");
                    break;
            }
        }
        return text.ToString();
    }

    private static string TextOf(JsonObject part) => part["text"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";

    /// <summary>Applies <see cref="RewriteChatJson"/> to every <c>data:</c> line of a server-sent event stream.</summary>
    private sealed class SseRewriteStream(Stream inner) : Stream
    {
        private readonly StreamReader _reader = new(inner, Encoding.UTF8);
        private byte[] _pending = [];
        private int _offset;
        private bool _done;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (_offset >= _pending.Length && !_done)
            {
                Fill(_reader.ReadLine());
            }
            return CopyPending(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_offset >= _pending.Length && !_done)
            {
                Fill(await _reader.ReadLineAsync(cancellationToken));
            }
            return CopyPending(buffer.Span);
        }

        private void Fill(string? line)
        {
            if (line is null)
            {
                _done = true;
                return;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = line[5..].TrimStart();
                if (payload != "[DONE]")
                {
                    var rewritten = RewriteChatJson(payload);
                    if (!ReferenceEquals(rewritten, payload))
                    {
                        line = "data: " + rewritten;
                    }
                }
            }
            _pending = Encoding.UTF8.GetBytes(line + "\n");
            _offset = 0;
        }

        private int CopyPending(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, _pending.Length - _offset);
            _pending.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _reader.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// Reasoning for Mistral (spec 33 §6.2): maps the requested effort to one the model lists in <c>reasoning_efforts</c>
/// and turns the thinking text that <see cref="MistralRequestPolicy"/> lifted out of the answer into
/// <see cref="TextReasoningContent"/>.
/// </summary>
#pragma warning disable SCME0001 // JSON patch is marked experimental; it is how the SDK keeps and sends fields it has no property for.
public sealed class MistralChatClient(IChatClient inner, Func<CancellationToken, Task<IReadOnlyList<string>>> reasoningEfforts) : DelegatingChatClient(inner)
{
    /// <summary>Mistral's effort levels from least to most.</summary>
    private static readonly string[] Levels = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var response = await base.GetResponseAsync(messages, await MapAsync(options, cancellationToken), cancellationToken);
        if (response.RawRepresentation is OpenAI.Chat.ChatCompletion completion && ReasoningOf(ref completion.Patch) is { } reasoning
            && response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant) is { } message)
        {
            message.Contents.Insert(0, new TextReasoningContent(reasoning));
        }
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var mapped = await MapAsync(options, cancellationToken);
        await foreach (var update in base.GetStreamingResponseAsync(messages, mapped, cancellationToken))
        {
            if (update.RawRepresentation is OpenAI.Chat.StreamingChatCompletionUpdate chunk && ReasoningOf(ref chunk.Patch) is { } reasoning)
            {
                update.Contents.Insert(0, new TextReasoningContent(reasoning));
            }
            yield return update;
        }
    }

    private static string? ReasoningOf(ref JsonPatch patch)
    {
        var path = "$."u8.ToArray().Concat(Encoding.UTF8.GetBytes(MistralRequestPolicy.ReasoningProperty)).ToArray();
        return patch.Contains(path) && patch.GetString(path) is { Length: > 0 } text ? text : null;
    }

    private async Task<ChatOptions?> MapAsync(ChatOptions? options, CancellationToken ct)
    {
        if (options?.Reasoning?.Effort is not { } effort)
        {
            return options;
        }
        var requested = effort switch
        {
            Microsoft.Extensions.AI.ReasoningEffort.None => "none",
            Microsoft.Extensions.AI.ReasoningEffort.Low => "low",
            Microsoft.Extensions.AI.ReasoningEffort.Medium => "medium",
            Microsoft.Extensions.AI.ReasoningEffort.High => "high",
            _ => "xhigh",
        };
        var value = Nearest(requested, await reasoningEfforts(ct));
        var mapped = options.Clone();
        mapped.Reasoning = null;
        var previous = options.RawRepresentationFactory;
        mapped.RawRepresentationFactory = client =>
        {
            var completion = previous?.Invoke(client) as OpenAI.Chat.ChatCompletionOptions ?? new OpenAI.Chat.ChatCompletionOptions();
            completion.Patch.Set("$.reasoning_effort"u8, value);
            return completion;
        };
        return mapped;
    }

    /// <summary>
    /// The listed level closest to <paramref name="requested"/>, the lower one on a tie; <paramref name="requested"/>
    /// itself when it is listed or when the list is empty or unknown.
    /// </summary>
    public static string Nearest(string requested, IReadOnlyList<string> listed)
    {
        ArgumentNullException.ThrowIfNull(listed);
        var known = listed.Select(l => (Level: l, Index: Array.IndexOf(Levels, l))).Where(l => l.Index >= 0).ToList();
        var index = Array.IndexOf(Levels, requested);
        if (known.Count == 0 || index < 0 || known.Any(l => l.Index == index))
        {
            return requested;
        }
        return known.OrderBy(l => Math.Abs(l.Index - index)).ThenBy(l => l.Index).First().Level;
    }
}
#pragma warning restore SCME0001
