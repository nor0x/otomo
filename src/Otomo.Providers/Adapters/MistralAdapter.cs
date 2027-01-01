using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Http;

namespace Otomo.Providers.Adapters;

/// <summary>
/// <see cref="ProviderKind.Mistral"/> (spec 33 §5.1, §6.1, §6.3): Mistral's native Chat Completions and embeddings API
/// through the OpenAI SDK, with <see cref="MistralRequestPolicy"/> fixing the fields Mistral names differently or
/// rejects, and discovery from <c>/v1/models</c> capabilities. An empty base URL means the global endpoint.
/// </summary>
public sealed class MistralAdapter(ProviderHttpClients http, TimeProvider time) : OpenAISdkAdapter(http)
{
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
        CreateOpenAIClient(connection, apiKey).GetChatClient(modelId).AsIChatClient();

    public override async Task<IReadOnlyList<DiscoveredModel>> DiscoverModelsAsync(ProviderConnection connection, string apiKey, CancellationToken ct)
    {
        using var document = await GetJsonAsync(connection, apiKey, Combine(ApiBase(connection), "models"), ct);
        return ParseModels(document.RootElement, time.GetUtcNow());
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

    /// <summary>
    /// One chat completion or stream chunk: <c>finish_reason</c> <c>model_length</c> → <c>length</c>, <c>error</c> →
    /// <see cref="ModelCallException"/>; tool call <c>arguments</c> given as a JSON object → a string.
    /// Returns the same instance when nothing changed.
    /// </summary>
    public static string RewriteChatJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (!json.Contains("\"finish_reason\"", StringComparison.Ordinal) && !json.Contains("\"arguments\"", StringComparison.Ordinal))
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
        return changed ? root.ToJsonString() : json;
    }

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
