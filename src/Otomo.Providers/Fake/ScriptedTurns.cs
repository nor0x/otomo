using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Otomo.Core;

namespace Otomo.Providers.Fake;

/// <summary>
/// A scripted model, used by the test-only <c>Fake</c> provider (spec 04 §10) and by <c>FakeChatClient</c> in tests.
/// Stored as JSON: <c>{ "turns": [ { "text": ["Hel", "lo"], "toolCalls": [...], "usage": {...} } ] }</c>.
/// </summary>
public sealed record ChatScript
{
    public string? Description { get; init; }
    public IReadOnlyList<ScriptedTurn> Turns { get; init; } = [];

    public static ChatScript Parse(string json) =>
        JsonSerializer.Deserialize<ChatScript>(json, OtomoJson.Options) ?? throw new FormatException("The chat script is empty.");
}

/// <summary>One model response: text chunks, reasoning, tool calls, usage, an error, and delays.</summary>
public sealed record ScriptedTurn
{
    /// <summary>Streamed in this order, one update per chunk.</summary>
    public IReadOnlyList<string> Text { get; init; } = [];
    public string? Reasoning { get; init; }
    public IReadOnlyList<ScriptedToolCall> ToolCalls { get; init; } = [];
    public ScriptedUsage? Usage { get; init; }

    /// <summary>Thrown instead of answering; with <see cref="ErrorAfterChunks"/> it is thrown mid-stream.</summary>
    public ScriptedError? Error { get; init; }

    /// <summary>Number of text chunks streamed before <see cref="Error"/> is thrown; 0 = before anything.</summary>
    public int ErrorAfterChunks { get; init; }

    /// <summary>Delay before each streamed update.</summary>
    public int DelayMs { get; init; }

    public string? FinishReason { get; init; }

    public static ScriptedTurn FromText(params string[] chunks) => new() { Text = chunks };
}

public sealed record ScriptedToolCall(string Name, JsonElement? Arguments = null, string? Id = null);

public sealed record ScriptedUsage(long InputTokens = 0, long OutputTokens = 0, long CachedInputTokens = 0);

public sealed record ScriptedError(ModelCallErrorKind Kind, string Message = "Scripted error", double? RetryAfterSeconds = null);

/// <summary>Turns a <see cref="ScriptedTurn"/> into Microsoft.Extensions.AI responses.</summary>
public static class ScriptedTurnPlayer
{
    public static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(
        ScriptedTurn turn, string modelId, TimeProvider time, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var responseId = "resp_" + Guid.CreateVersion7().ToString("N");
        var messageId = "msg_" + Guid.CreateVersion7().ToString("N");
        if (turn.Error is { } early && turn.ErrorAfterChunks <= 0)
        {
            throw ToException(early);
        }
        if (turn.Reasoning is { Length: > 0 } reasoning)
        {
            await DelayAsync(turn, time, ct);
            yield return Update(responseId, messageId, modelId, new TextReasoningContent(reasoning));
        }
        for (var i = 0; i < turn.Text.Count; i++)
        {
            if (turn.Error is { } late && i == turn.ErrorAfterChunks)
            {
                throw ToException(late);
            }
            await DelayAsync(turn, time, ct);
            yield return Update(responseId, messageId, modelId, new TextContent(turn.Text[i]));
        }
        if (turn.Error is { } final)
        {
            throw ToException(final);
        }
        for (var i = 0; i < turn.ToolCalls.Count; i++)
        {
            await DelayAsync(turn, time, ct);
            yield return Update(responseId, messageId, modelId, ToCall(turn.ToolCalls[i], i));
        }
        var last = Update(responseId, messageId, modelId, turn.Usage is { } usage ? new UsageContent(ToUsage(usage)) : null);
        last.FinishReason = turn.FinishReason is { } reason ? new ChatFinishReason(reason)
            : turn.ToolCalls.Count > 0 ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop;
        yield return last;
    }

    public static async Task<ChatResponse> RespondAsync(ScriptedTurn turn, string modelId, TimeProvider time, CancellationToken ct)
    {
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in StreamAsync(turn, modelId, time, ct))
        {
            updates.Add(update);
        }
        return updates.ToChatResponse();
    }

    public static UsageDetails ToUsage(ScriptedUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return new UsageDetails
        {
            InputTokenCount = usage.InputTokens,
            OutputTokenCount = usage.OutputTokens,
            CachedInputTokenCount = usage.CachedInputTokens,
            TotalTokenCount = usage.InputTokens + usage.OutputTokens,
        };
    }

    public static ModelCallException ToException(ScriptedError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new ModelCallException(error.Kind, error.Message,
            retryAfter: error.RetryAfterSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
    }

    private static FunctionCallContent ToCall(ScriptedToolCall call, int index)
    {
        var arguments = call.Arguments is { ValueKind: JsonValueKind.Object } json
            ? JsonSerializer.Deserialize<Dictionary<string, object?>>(json.GetRawText(), OtomoJson.Options)
            : new Dictionary<string, object?>();
        return new FunctionCallContent(call.Id ?? $"call_{index + 1}", call.Name, arguments);
    }

    private static ChatResponseUpdate Update(string responseId, string messageId, string modelId, AIContent? content) =>
        new(ChatRole.Assistant, content is null ? [] : [content]) { ResponseId = responseId, MessageId = messageId, ModelId = modelId };

    private static Task DelayAsync(ScriptedTurn turn, TimeProvider time, CancellationToken ct) =>
        turn.DelayMs > 0 ? Task.Delay(TimeSpan.FromMilliseconds(turn.DelayMs), time, ct) : Task.CompletedTask;
}

/// <summary>
/// Plays a <see cref="ChatScript"/> statelessly: the turn is chosen by the number of assistant messages already in
/// the conversation, so reruns after a crash get the same answer. Past the end, the last turn repeats.
/// </summary>
public sealed class ScriptedChatClient(ChatScript script, string modelId, TimeProvider time) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        ScriptedTurnPlayer.RespondAsync(TurnFor(messages), modelId, time, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        ScriptedTurnPlayer.StreamAsync(TurnFor(messages), modelId, time, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose() { }

    private ScriptedTurn TurnFor(IEnumerable<ChatMessage> messages)
    {
        if (script.Turns.Count == 0)
        {
            return ScriptedTurn.FromText("");
        }
        var index = messages.Count(m => m.Role == ChatRole.Assistant);
        return script.Turns[Math.Min(index, script.Turns.Count - 1)];
    }
}

/// <summary>Answers with the last user message, so a test can chat without writing a script.</summary>
public sealed class EchoChatClient(string modelId, TimeProvider time) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        ScriptedTurnPlayer.RespondAsync(Turn(messages), modelId, time, cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        ScriptedTurnPlayer.StreamAsync(Turn(messages), modelId, time, cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose() { }

    private static ScriptedTurn Turn(IEnumerable<ChatMessage> messages)
    {
        var list = messages.ToList();
        var text = list.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var input = list.Sum(m => m.Text.Length) / 4;
        return new ScriptedTurn
        {
            Text = ["Echo: ", text],
            Usage = new ScriptedUsage(InputTokens: Math.Max(1, input), OutputTokens: Math.Max(1, text.Length / 4)),
        };
    }
}

/// <summary>Deterministic 8-dimensional vectors from a hash of the text.</summary>
public sealed class FakeEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
{
    public const int Dimensions = 8;

    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values.ToList();
        var result = new GeneratedEmbeddings<Embedding<float>>(list.Select(v => new Embedding<float>(Vector(v))))
        {
            Usage = new UsageDetails { InputTokenCount = list.Sum(v => Math.Max(1, v.Length / 4)), OutputTokenCount = 0 },
        };
        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose() { }

    private static float[] Vector(string text)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
        var vector = new float[Dimensions];
        for (var i = 0; i < Dimensions; i++)
        {
            vector[i] = (hash[i] - 128) / 128f;
        }
        var length = MathF.Sqrt(vector.Sum(x => x * x));
        return length == 0 ? vector : vector.Select(x => x / length).ToArray();
    }
}
