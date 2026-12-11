using System.Text.Json;
using Otomo.Core;
using Otomo.Core.Entities;
using Otomo.Providers.Pipeline;

namespace Otomo.Providers.Catalog;

/// <summary>One entry of the built-in catalog (spec 04 §4). Null fields say nothing about the model.</summary>
public sealed record KnownModel
{
    public ProviderKind ProviderKind { get; init; }
    public string ModelIdPattern { get; init; } = "*";
    public string? DisplayName { get; init; }
    public int? ContextWindow { get; init; }
    public int? MaxOutputTokens { get; init; }
    public bool? SupportsTools { get; init; }
    public bool? SupportsVision { get; init; }
    public bool? SupportsReasoning { get; init; }
    public bool? IsEmbedding { get; init; }
    public int? EmbeddingDimensions { get; init; }
    public decimal? InputPricePerMTokUsd { get; init; }
    public decimal? OutputPricePerMTokUsd { get; init; }
    public decimal? CachedInputPricePerMTokUsd { get; init; }
}

public sealed record KnownModelsDocument(int Version, IReadOnlyList<KnownModel> Models);

/// <summary>The built-in, versioned catalog of well-known models (embedded <c>known-models.json</c>).</summary>
public sealed class KnownModels(KnownModelsDocument document)
{
    public static KnownModels Embedded { get; } = Load();

    public int Version => document.Version;

    public IReadOnlyList<KnownModel> Models => document.Models;

    /// <summary>The best entry for a model: an exact ID match first, then the longest matching glob pattern.</summary>
    public KnownModel? Match(ProviderKind kind, string modelId)
    {
        var candidates = document.Models.Where(m => m.ProviderKind == kind).ToList();
        return candidates.FirstOrDefault(m => !m.ModelIdPattern.Contains('*', StringComparison.Ordinal) && m.ModelIdPattern == modelId)
            ?? candidates
                .Where(m => m.ModelIdPattern.Contains('*', StringComparison.Ordinal) && Glob.IsMatch(m.ModelIdPattern, modelId))
                .OrderByDescending(m => m.ModelIdPattern.Length)
                .FirstOrDefault();
    }

    private static KnownModels Load()
    {
        using var stream = typeof(KnownModels).Assembly.GetManifestResourceStream("Otomo.Providers.known-models.json")
            ?? throw new InvalidOperationException("known-models.json is not embedded.");
        return new KnownModels(JsonSerializer.Deserialize<KnownModelsDocument>(stream, OtomoJson.Options)
            ?? throw new InvalidOperationException("known-models.json is empty."));
    }
}

/// <summary><c>*</c> matches any run of characters (case-sensitive, like model IDs).</summary>
public static class Glob
{
    public static bool IsMatch(string pattern, string value)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        ArgumentNullException.ThrowIfNull(value);
        var parts = pattern.Split('*');
        if (!value.StartsWith(parts[0], StringComparison.Ordinal))
        {
            return false;
        }
        var position = parts[0].Length;
        for (var i = 1; i < parts.Length - 1; i++)
        {
            var found = value.IndexOf(parts[i], position, StringComparison.Ordinal);
            if (found < 0)
            {
                return false;
            }
            position = found + parts[i].Length;
        }
        var last = parts[^1];
        return parts.Length == 1 ? value.Length == position : value.Length - position >= last.Length && value.EndsWith(last, StringComparison.Ordinal);
    }
}

/// <summary>
/// Merges a discovered model with the catalog into a <see cref="ModelInfo"/> (spec 04 §4).
/// Precedence per field: manual &gt; discovered &gt; catalog.
/// </summary>
public static class ModelInfoMerger
{
    /// <summary>
    /// Updates <paramref name="target"/> (a new row, or the stored one) from discovery and the catalog. Stored rows with
    /// <see cref="ModelInfoSource.Manual"/> keep every field the user set; only <c>FetchedAt</c> and visibility change.
    /// Returns true when anything changed.
    /// </summary>
    public static bool Apply(ModelInfo target, DiscoveredModel discovered, KnownModel? known, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(discovered);
        var before = Snapshot(target);
        target.FetchedAt = now;
        if (target.Source != ModelInfoSource.Manual)
        {
            target.DisplayName = discovered.DisplayName ?? known?.DisplayName ?? discovered.ModelId;
            target.ContextWindow = discovered.ContextWindow ?? known?.ContextWindow;
            target.MaxOutputTokens = discovered.MaxOutputTokens ?? known?.MaxOutputTokens;
            target.SupportsTools = discovered.SupportsTools ?? known?.SupportsTools ?? false;
            target.SupportsVision = discovered.SupportsVision ?? known?.SupportsVision ?? false;
            target.SupportsReasoning = discovered.SupportsReasoning ?? known?.SupportsReasoning ?? false;
            target.IsEmbedding = discovered.IsEmbedding ?? known?.IsEmbedding ?? false;
            target.EmbeddingDimensions = discovered.EmbeddingDimensions ?? known?.EmbeddingDimensions;
            target.InputPricePerMTokMicroUsd = ToMicro(discovered.InputPricePerMTokUsd ?? known?.InputPricePerMTokUsd);
            target.OutputPricePerMTokMicroUsd = ToMicro(discovered.OutputPricePerMTokUsd ?? known?.OutputPricePerMTokUsd);
            target.CachedInputPricePerMTokMicroUsd = ToMicro(discovered.CachedInputPricePerMTokUsd ?? known?.CachedInputPricePerMTokUsd);
        }
        return Snapshot(target) != before;
    }

    private static long? ToMicro(decimal? usd) => usd is { } value ? UsageCost.ToMicroUsd(value) : null;

    /// <summary>The fields a refresh can change, except FetchedAt (which always changes).</summary>
    private static string Snapshot(ModelInfo m) => string.Join('|',
        m.DisplayName, m.ContextWindow, m.MaxOutputTokens, m.SupportsTools, m.SupportsVision, m.SupportsReasoning, m.IsEmbedding,
        m.EmbeddingDimensions, m.InputPricePerMTokMicroUsd, m.OutputPricePerMTokMicroUsd, m.CachedInputPricePerMTokMicroUsd, m.Hidden);
}
