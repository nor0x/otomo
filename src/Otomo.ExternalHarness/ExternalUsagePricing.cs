using Otomo.Core;
using Otomo.Providers.Catalog;
using Otomo.Providers.Pipeline;

namespace Otomo.ExternalHarness;

/// <summary>Cost and value of an external run's usage (spec 28 §6.9).</summary>
public static class ExternalUsagePricing
{
    /// <summary>
    /// Settles <see cref="ExternalRunState.CostMicroUsd"/> and <see cref="ExternalRunState.ValueMicroUsd"/>. With an API key
    /// (the agent's or an account's) or any account, a CLI without a reported cost (Codex) is priced from the known-models
    /// catalog. A subscription account's amount is value at API prices and its cost is zero. An agent signed in inside its
    /// own sandbox keeps spec 08's behavior: what the CLI reported, or zero.
    /// </summary>
    public static void Price(ExternalRunState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.AccountAuth is null && !s.ApiKeyAuth)
        {
            return;
        }
        if (!s.CostReported)
        {
            s.CostMicroUsd = CatalogMicroUsd(s.Cli, s.Model, s.InputTokens, s.OutputTokens, s.CachedInputTokens) ?? 0;
        }
        if (s.AccountAuth == CliAccountAuth.Subscription)
        {
            s.ValueMicroUsd = s.CostMicroUsd;
            s.CostMicroUsd = 0;
        }
    }

    /// <summary>Tokens × the catalog's API price of the CLI's model; null when the model or its price is unknown.</summary>
    public static long? CatalogMicroUsd(ExternalCliKind cli, string? model, long input, long output, long cached)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }
        var kind = cli == ExternalCliKind.Codex ? ProviderKind.OpenAI : ProviderKind.Anthropic;
        if (KnownModels.Embedded.Match(kind, model) is not { InputPricePerMTokUsd: { } inputPrice, OutputPricePerMTokUsd: { } outputPrice } known)
        {
            return null;
        }
        var info = new Otomo.Core.Entities.ModelInfo
        {
            ModelId = model,
            InputPricePerMTokMicroUsd = UsageCost.ToMicroUsd(inputPrice),
            OutputPricePerMTokMicroUsd = UsageCost.ToMicroUsd(outputPrice),
            CachedInputPricePerMTokMicroUsd = known.CachedInputPricePerMTokUsd is { } cachedPrice ? UsageCost.ToMicroUsd(cachedPrice) : null,
        };
        return UsageCost.ComputeMicroUsd(new Microsoft.Extensions.AI.UsageDetails { InputTokenCount = input, OutputTokenCount = output, CachedInputTokenCount = cached }, info);
    }
}
