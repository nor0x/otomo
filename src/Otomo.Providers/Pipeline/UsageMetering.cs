using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Entities;

namespace Otomo.Providers.Pipeline;

/// <summary>
/// Carries the <see cref="ModelCallContext"/> of a call through the cached pipeline in the options'
/// additional properties; the metering layer takes it out before the request goes further.
/// </summary>
public static class ModelCallContextProperty
{
    public const string Key = "otomo.modelCallContext";

    public static ChatOptions With(ChatOptions? options, ModelCallContext context)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        copy.AdditionalProperties = copy.AdditionalProperties is null ? [] : new(copy.AdditionalProperties);
        copy.AdditionalProperties[Key] = context;
        return copy;
    }

    public static EmbeddingGenerationOptions With(EmbeddingGenerationOptions? options, ModelCallContext context)
    {
        var copy = options?.Clone() ?? new EmbeddingGenerationOptions();
        copy.AdditionalProperties = copy.AdditionalProperties is null ? [] : new(copy.AdditionalProperties);
        copy.AdditionalProperties[Key] = context;
        return copy;
    }

    /// <summary>Takes the context out; the returned options no longer contain it.</summary>
    public static (ModelCallContext? Context, ChatOptions? Options) Take(ChatOptions? options)
    {
        if (options?.AdditionalProperties?.TryGetValue(Key, out var value) != true)
        {
            return (null, options);
        }
        var copy = options.Clone();
        copy.AdditionalProperties = new(options.AdditionalProperties!);
        copy.AdditionalProperties.Remove(Key);
        if (copy.AdditionalProperties.Count == 0)
        {
            copy.AdditionalProperties = null;
        }
        return (value as ModelCallContext, copy);
    }

    public static (ModelCallContext? Context, EmbeddingGenerationOptions? Options) Take(EmbeddingGenerationOptions? options)
    {
        if (options?.AdditionalProperties?.TryGetValue(Key, out var value) != true)
        {
            return (null, options);
        }
        var copy = options.Clone();
        copy.AdditionalProperties = new(options.AdditionalProperties!);
        copy.AdditionalProperties.Remove(Key);
        if (copy.AdditionalProperties.Count == 0)
        {
            copy.AdditionalProperties = null;
        }
        return (value as ModelCallContext, copy);
    }
}

/// <summary>
/// Puts a call's context into every request; wraps the cached pipeline per call (cheap). Disposing it leaves the
/// shared pipeline alone.
/// </summary>
public sealed class ModelCallContextChatClient(IChatClient inner, ModelCallContext context) : IChatClient
{
    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.GetResponseAsync(messages, ModelCallContextProperty.With(options, context), cancellationToken);

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.GetStreamingResponseAsync(messages, ModelCallContextProperty.With(options, context), cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : inner.GetService(serviceType!, serviceKey);

    public void Dispose() { }
}

public sealed class ModelCallContextEmbeddingGenerator(IEmbeddingGenerator<string, Embedding<float>> inner, ModelCallContext context)
    : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
        inner.GenerateAsync(values, ModelCallContextProperty.With(options, context), cancellationToken);

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType?.IsInstanceOfType(this) == true ? this : inner.GetService(serviceType!, serviceKey);

    public void Dispose() { }
}

/// <summary>Writes usage records (spec 04 §6.2) with cost from the model's prices.</summary>
public sealed class UsageRecorder(IServiceScopeFactory scopes, ILogger<UsageRecorder> logger)
{
    public async Task RecordAsync(ProviderConnection connection, string modelId, ModelCallContext context, UsageDetails usage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(usage);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IProviderStore>();
            var model = await store.GetModelAsync(new ModelRef(connection.Id, modelId), ct);
            var cost = UsageCost.ComputeMicroUsd(usage, model);
            if (cost is null)
            {
                logger.LogDebug("No prices for model {ModelId} on connection {ConnectionId}; recording cost 0", modelId, connection.Id);
            }
            var cached = usage.CachedInputTokenCount ?? 0;
            ModelTelemetry.Record(modelId, context.Purpose, usage.InputTokenCount ?? 0, usage.OutputTokenCount ?? 0, cached, cost ?? 0);
            await store.AddUsageAsync(new UsageRecord
            {
                WorkspaceId = connection.WorkspaceId,
                AgentId = context.AgentId,
                RunId = context.RunId,
                StepId = context.StepId,
                ConnectionId = connection.Id,
                ModelId = modelId,
                Purpose = context.Purpose,
                InputTokens = usage.InputTokenCount ?? 0,
                OutputTokens = usage.OutputTokenCount ?? 0,
                CachedInputTokens = cached,
                CostMicroUsd = cost ?? 0,
            }, CancellationToken.None); // the call happened: record it even if the caller is gone
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Metering must never fail a model call that succeeded.
            logger.LogWarning(ex, "Could not record usage for model {ModelId} on connection {ConnectionId}", modelId, connection.Id);
        }
    }
}

public static class UsageCost
{
    /// <summary>
    /// Cost in micro-USD. Input tokens include cached ones (the Microsoft.Extensions.AI convention); cached tokens are
    /// billed at the cached price, or the input price when there is none. Null when the model has no prices.
    /// </summary>
    public static long? ComputeMicroUsd(UsageDetails usage, ModelInfo? model)
    {
        ArgumentNullException.ThrowIfNull(usage);
        if (model?.InputPricePerMTokMicroUsd is not { } inputPrice || model.OutputPricePerMTokMicroUsd is not { } outputPrice)
        {
            return null;
        }
        var cachedPrice = model.CachedInputPricePerMTokMicroUsd ?? inputPrice;
        var input = usage.InputTokenCount ?? 0;
        var cached = Math.Min(usage.CachedInputTokenCount ?? 0, input);
        var output = usage.OutputTokenCount ?? 0;
        var total = ((decimal)(input - cached) * inputPrice) + ((decimal)cached * cachedPrice) + ((decimal)output * outputPrice);
        return (long)Math.Round(total / 1_000_000m, MidpointRounding.AwayFromZero);
    }

    public static long ToMicroUsd(decimal usd) => (long)Math.Round(usd * 1_000_000m, MidpointRounding.AwayFromZero);
}

/// <summary>Records a usage record after each response, or at the end of a stream (spec 04 §6.2).</summary>
public sealed class UsageMeteringChatClient(IChatClient inner, UsageRecorder recorder, ProviderConnection connection, string modelId)
    : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (context, inner) = ModelCallContextProperty.Take(options);
        var response = await base.GetResponseAsync(messages, inner, cancellationToken);
        if (response.Usage is { } usage)
        {
            await recorder.RecordAsync(connection, modelId, context ?? new ModelCallContext(ModelPurpose.Chat), usage, cancellationToken);
        }
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (context, inner) = ModelCallContextProperty.Take(options);
        UsageDetails? usage = null;
        try
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, inner, cancellationToken))
            {
                foreach (var content in update.Contents.OfType<UsageContent>())
                {
                    (usage ??= new UsageDetails()).Add(content.Details);
                }
                yield return update;
            }
        }
        finally
        {
            // Also when the stream fails or the caller stops early: tokens spent so far are billed.
            if (usage is not null)
            {
                await recorder.RecordAsync(connection, modelId, context ?? new ModelCallContext(ModelPurpose.Chat), usage, CancellationToken.None);
            }
        }
    }
}

public sealed class UsageMeteringEmbeddingGenerator(
    IEmbeddingGenerator<string, Embedding<float>> inner, UsageRecorder recorder, ProviderConnection connection, string modelId)
    : DelegatingEmbeddingGenerator<string, Embedding<float>>(inner)
{
    public override async Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
        IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var (context, inner) = ModelCallContextProperty.Take(options);
        var result = await base.GenerateAsync(values, inner, cancellationToken);
        if (result.Usage is { } usage)
        {
            await recorder.RecordAsync(connection, modelId, context ?? new ModelCallContext(ModelPurpose.Embedding), usage, cancellationToken);
        }
        return result;
    }
}

/// <summary>Model metrics (spec 18 §5.2): <c>otomo.model.tokens</c> by model and direction, <c>otomo.model.cost_usd</c> by model.</summary>
public static class ModelTelemetry
{
    public const string Name = ModelClientFactory.ActivitySourceName;

    public static readonly System.Diagnostics.Metrics.Meter Meter = new(Name);

    private static readonly System.Diagnostics.Metrics.Counter<long> Tokens = Meter.CreateCounter<long>("otomo.model.tokens",
        description: "Tokens of model calls by model and direction (input, output, cached_input)");

    private static readonly System.Diagnostics.Metrics.Counter<double> Cost = Meter.CreateCounter<double>("otomo.model.cost_usd", "USD",
        "Cost of model calls by model");

    public static void Record(string modelId, ModelPurpose purpose, long input, long output, long cachedInput, long costMicroUsd)
    {
        var model = new KeyValuePair<string, object?>("gen_ai.request.model", modelId);
        var kind = new KeyValuePair<string, object?>("otomo.purpose", purpose.ToString());
        Tokens.Add(input, model, kind, new KeyValuePair<string, object?>("direction", "input"));
        Tokens.Add(output, model, kind, new KeyValuePair<string, object?>("direction", "output"));
        if (cachedInput > 0)
        {
            Tokens.Add(cachedInput, model, kind, new KeyValuePair<string, object?>("direction", "cached_input"));
        }
        Cost.Add(costMicroUsd / 1_000_000d, model, kind);
    }
}
