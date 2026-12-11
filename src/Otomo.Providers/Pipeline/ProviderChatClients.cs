using Microsoft.Extensions.AI;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;

namespace Otomo.Providers.Pipeline;

/// <summary>
/// Adds Anthropic prompt-caching breakpoints (spec 04 §5.2): at the end of the system prompt, which also caches the
/// tool definitions before it (Anthropic orders the prefix tools → system → messages), and at the end of the last
/// message, so the next call reuses the whole history. The caller's messages are never changed; marked ones are copied.
/// </summary>
public sealed class AnthropicPromptCachingChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (marked, markedOptions) = AddBreakpoints(messages, options);
        return base.GetResponseAsync(marked, markedOptions, cancellationToken);
    }

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (marked, markedOptions) = AddBreakpoints(messages, options);
        return base.GetStreamingResponseAsync(marked, markedOptions, cancellationToken);
    }

    public static (List<ChatMessage> Messages, ChatOptions? Options) AddBreakpoints(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages.ToList();
        // Instructions in the options become a system message we can mark.
        if (options?.Instructions is { Length: > 0 } instructions && !list.Any(m => m.Role == ChatRole.System))
        {
            options = options.Clone();
            options.Instructions = null;
            list.Insert(0, new ChatMessage(ChatRole.System, instructions));
        }
        var lastSystem = list.FindLastIndex(m => m.Role == ChatRole.System);
        if (lastSystem >= 0)
        {
            list[lastSystem] = MarkLastContent(list[lastSystem]);
        }
        var last = list.Count - 1;
        if (last >= 0 && last != lastSystem)
        {
            list[last] = MarkLastContent(list[last]);
        }
        return (list, options);
    }

    private static ChatMessage MarkLastContent(ChatMessage message)
    {
        var index = message.Contents.Count - 1;
        while (index >= 0 && Copy(message.Contents[index]) is null)
        {
            index--;
        }
        if (index < 0)
        {
            return message;
        }
        var copy = message.Clone();
        copy.Contents = [.. message.Contents];
        copy.Contents[index] = Copy(message.Contents[index])!.WithCacheControl((Anthropic.Models.Messages.Ttl?)null);
        return copy;
    }

    /// <summary>Copies content kinds that take a cache breakpoint (thinking blocks do not).</summary>
    private static AIContent? Copy(AIContent content)
    {
        AIContent? copy = content switch
        {
            TextContent text => new TextContent(text.Text),
            FunctionResultContent result => new FunctionResultContent(result.CallId, result.Result) { Exception = result.Exception },
            FunctionCallContent call => new FunctionCallContent(call.CallId, call.Name, call.Arguments),
            DataContent data => new DataContent(data.Data, data.MediaType) { Name = data.Name },
            UriContent uri => new UriContent(uri.Uri, uri.MediaType),
            _ => null,
        };
        if (copy is not null)
        {
            copy.RawRepresentation = content.RawRepresentation;
            copy.AdditionalProperties = content.AdditionalProperties is null ? null : new(content.AdditionalProperties);
        }
        return copy;
    }
}

/// <summary>
/// Sends the reasoning effort as OpenRouter's <c>reasoning: { effort }</c> object (spec 04 §5.2) instead of
/// OpenAI's <c>reasoning_effort</c>.
/// </summary>
public sealed class OpenRouterReasoningChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(messages, Map(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(messages, Map(options), cancellationToken);

    public static ChatOptions? Map(ChatOptions? options)
    {
        if (options?.Reasoning?.Effort is not { } effort)
        {
            return options;
        }
        var value = effort switch
        {
            ReasoningEffort.None => "none",
            ReasoningEffort.Low => "low",
            ReasoningEffort.Medium => "medium",
            ReasoningEffort.High => "high",
            _ => "xhigh",
        };
        var mapped = options.Clone();
        mapped.Reasoning = null;
        var previous = options.RawRepresentationFactory;
        mapped.RawRepresentationFactory = client =>
        {
            var completion = previous?.Invoke(client) as ChatCompletionOptions ?? new ChatCompletionOptions();
#pragma warning disable SCME0001 // JSON patch is marked experimental; it is the SDK's only way to send OpenRouter's reasoning object.
            completion.Patch.Set("$.reasoning"u8, BinaryData.FromString($$"""{"effort":"{{value}}"}"""));
#pragma warning restore SCME0001
            return completion;
        };
        return mapped;
    }
}

/// <summary>Drops the reasoning effort for models without <c>SupportsReasoning</c> (spec 04 §5.2).</summary>
public sealed class ReasoningGuardChatClient(IChatClient inner, bool supportsReasoning) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetResponseAsync(messages, Guard(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        base.GetStreamingResponseAsync(messages, Guard(options), cancellationToken);

    private ChatOptions? Guard(ChatOptions? options)
    {
        if (supportsReasoning || options?.Reasoning is null)
        {
            return options;
        }
        var guarded = options.Clone();
        guarded.Reasoning = null;
        return guarded;
    }
}

/// <summary>Maps otomo's <see cref="Core.ReasoningEffort"/> (spec 05) to Microsoft.Extensions.AI reasoning options.</summary>
public static class ReasoningMapping
{
    /// <summary>Null for <c>Default</c>: the provider's own default applies.</summary>
    public static ReasoningOptions? ToReasoningOptions(Core.ReasoningEffort effort) => effort switch
    {
        Core.ReasoningEffort.None => new ReasoningOptions { Effort = ReasoningEffort.None },
        Core.ReasoningEffort.Low => new ReasoningOptions { Effort = ReasoningEffort.Low },
        Core.ReasoningEffort.Medium => new ReasoningOptions { Effort = ReasoningEffort.Medium },
        Core.ReasoningEffort.High => new ReasoningOptions { Effort = ReasoningEffort.High },
        _ => null,
    };
}
