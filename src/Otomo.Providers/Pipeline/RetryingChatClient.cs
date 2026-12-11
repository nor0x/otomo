using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Otomo.Providers.Http;

namespace Otomo.Providers.Pipeline;

/// <summary>Retry settings (spec 04 §6.2): exponential backoff with jitter, base 1 s, max 30 s, honoring <c>Retry-After</c>.</summary>
public sealed class RetrySettings
{
    public int MaxRetries { get; init; } = 3;
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>A <c>Retry-After</c> longer than this is not waited for; the call fails instead.</summary>
    public TimeSpan MaxRetryAfter { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Waits between attempts; tests replace it to observe delays.</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (delay, ct) => Task.Delay(delay, ct);

    /// <summary>The wait before retry number <paramref name="retry"/> (1-based), or null when the call should fail now.</summary>
    public TimeSpan? DelayFor(int retry, ModelCallException error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (!error.IsTransient || retry > MaxRetries)
        {
            return null;
        }
        if (error.RetryAfter is { } retryAfter)
        {
            return retryAfter <= MaxRetryAfter ? retryAfter : null;
        }
        var exponential = BaseDelay * Math.Pow(2, retry - 1);
        var capped = exponential < MaxDelay ? exponential : MaxDelay;
        // Jitter in [50 %, 100 %] spreads out clients that failed together.
        return capped * (0.5 + (Random.Shared.NextDouble() / 2));
    }

    public static RetrySettings From(ProviderOptions options, RetryDelay delay)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(delay);
        return new RetrySettings { MaxRetries = options.MaxRetries, Delay = delay.WaitAsync };
    }
}

/// <summary>Waits between retries on the injected <see cref="TimeProvider"/>; tests replace it to record delays.</summary>
public class RetryDelay(TimeProvider time)
{
    public virtual Task WaitAsync(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, time, ct);
}

/// <summary>
/// Retries rate limits, outages, timeouts and connection resets (spec 04 §6.2). A streaming call is retried only if
/// it has not yielded anything yet. Every failure leaves as a <see cref="ModelCallException"/>; the caller's own
/// cancellation stays an <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class RetryingChatClient(IChatClient inner, Func<Exception, ModelCallException> classify, RetrySettings settings)
    : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        for (var retry = 1; ; retry++)
        {
            ModelCallException error;
            try
            {
                ProviderCallScope.Begin();
                return await base.GetResponseAsync(list, options, cancellationToken);
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                error = classify(ex);
            }
            await WaitOrThrowAsync(settings, retry, error, cancellationToken);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages as IList<ChatMessage> ?? messages.ToList();
        for (var retry = 1; ; retry++)
        {
            IAsyncEnumerator<ChatResponseUpdate>? stream = null;
            ModelCallException? error = null;
            var hasFirst = false;
            try
            {
                ProviderCallScope.Begin();
                stream = base.GetStreamingResponseAsync(list, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
                hasFirst = await stream.MoveNextAsync();
            }
            catch (Exception ex) when (!IsCallerCancellation(ex, cancellationToken))
            {
                error = classify(ex);
            }
            if (error is not null)
            {
                if (stream is not null)
                {
                    await stream.DisposeAsync();
                }
                await WaitOrThrowAsync(settings, retry, error, cancellationToken);
                continue;
            }

            // Content has reached the caller from here on: failures are no longer retried.
            try
            {
                if (!hasFirst)
                {
                    yield break;
                }
                yield return stream!.Current;
                while (await NextAsync(stream, cancellationToken))
                {
                    yield return stream.Current;
                }
            }
            finally
            {
                await stream!.DisposeAsync();
            }
            yield break;
        }
    }

    private async Task<bool> NextAsync(IAsyncEnumerator<ChatResponseUpdate> stream, CancellationToken ct)
    {
        try
        {
            return await stream.MoveNextAsync();
        }
        catch (Exception ex) when (!IsCallerCancellation(ex, ct))
        {
            throw classify(ex);
        }
    }

    internal static async Task WaitOrThrowAsync(RetrySettings settings, int retry, ModelCallException error, CancellationToken ct)
    {
        if (settings.DelayFor(retry, error) is not { } delay)
        {
            throw error;
        }
        await settings.Delay(delay, ct);
    }

    internal static bool IsCallerCancellation(Exception ex, CancellationToken ct) => ex is OperationCanceledException && ct.IsCancellationRequested;
}

/// <summary>The embedding counterpart of <see cref="RetryingChatClient"/>.</summary>
public sealed class RetryingEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> inner, Func<Exception, ModelCallException> classify, RetrySettings settings)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values as IList<string> ?? values.ToList();
        for (var retry = 1; ; retry++)
        {
            ModelCallException error;
            try
            {
                ProviderCallScope.Begin();
                return await base.GenerateAsync(list, options, cancellationToken);
            }
            catch (Exception ex) when (!RetryingChatClient.IsCallerCancellation(ex, cancellationToken))
            {
                error = classify(ex);
            }
            await RetryingChatClient.WaitOrThrowAsync(settings, retry, error, cancellationToken);
        }
    }
}

/// <summary>Splits large inputs into provider-sized batches (spec 04 §6.2: max 96 inputs per call by default).</summary>
public sealed class BatchingEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, int batchSize)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = values as IList<string> ?? values.ToList();
        if (list.Count <= batchSize)
        {
            return await base.GenerateAsync(list, options, cancellationToken);
        }
        var result = new GeneratedEmbeddings<Embedding<float>>(list.Count);
        foreach (var chunk in list.Chunk(batchSize))
        {
            var part = await base.GenerateAsync(chunk, options, cancellationToken);
            result.AddRange(part);
            if (part.Usage is { } usage)
            {
                (result.Usage ??= new UsageDetails()).Add(usage);
            }
        }
        return result;
    }
}
