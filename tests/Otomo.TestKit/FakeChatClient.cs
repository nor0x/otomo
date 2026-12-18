using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Otomo.Providers.Fake;

namespace Otomo.TestKit;

/// <summary>
/// The main scripted <see cref="IChatClient"/> fake (spec 04 §10): plays queued turns in order (text chunks, reasoning,
/// tool calls, usage, errors, delays) and records every request.
/// </summary>
public sealed class FakeChatClient(params ScriptedTurn[] turns) : IChatClient
{
    private readonly Queue<ScriptedTurn> _turns = new(turns);
    private readonly Lock _lock = new();

    public string ModelId { get; init; } = "fake-model";

    /// <summary>Used for <see cref="ScriptedTurn.DelayMs"/>; a <c>FakeTimeProvider</c> makes delays controllable.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public List<FakeChatRequest> Requests { get; } = [];

    /// <summary>Answers requests from their content (for parallel calls whose order is not fixed); null falls back to the queue.</summary>
    public Func<IReadOnlyList<ChatMessage>, ChatOptions?, ScriptedTurn?>? Responder { get; set; }

    public static FakeChatClient FromScript(ChatScript script) => new([.. script.Turns]);

    public FakeChatClient Enqueue(params ScriptedTurn[] more)
    {
        lock (_lock)
        {
            foreach (var turn in more)
            {
                _turns.Enqueue(turn);
            }
        }
        return this;
    }

    public int Remaining
    {
        get
        {
            lock (_lock)
            {
                return _turns.Count;
            }
        }
    }

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        ScriptedTurnPlayer.RespondAsync(Next(messages, options, streaming: false), ModelId, Time, cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var turn = Next(messages, options, streaming: true);
        await foreach (var update in ScriptedTurnPlayer.StreamAsync(turn, ModelId, Time, cancellationToken))
        {
            yield return update;
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : null;

    public void Dispose() { }

    private ScriptedTurn Next(IEnumerable<ChatMessage> messages, ChatOptions? options, bool streaming)
    {
        lock (_lock)
        {
            var list = messages.ToList();
            Requests.Add(new FakeChatRequest(list, options?.Clone(), streaming));
            if (Responder?.Invoke(list, options) is { } answer)
            {
                return answer;
            }
            return _turns.TryDequeue(out var turn)
                ? turn
                : throw new InvalidOperationException($"FakeChatClient has no scripted turn left for request {Requests.Count}.");
        }
    }
}

public sealed record FakeChatRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options, bool Streaming);
