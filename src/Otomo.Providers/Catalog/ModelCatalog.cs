using Microsoft.Extensions.Logging;
using Otomo.Core;
using Otomo.Core.Abstractions;
using Otomo.Core.Entities;

namespace Otomo.Providers.Catalog;

/// <summary>Model discovery, merge with the known-models catalog, and lookups (spec 04 §4, §6.4). Scoped.</summary>
public sealed class ModelCatalog(
    IProviderStore store,
    ProviderAdapters adapters,
    ProviderSecrets secrets,
    KnownModels known,
    TimeProvider time,
    ILogger<ModelCatalog> logger) : IModelCatalog
{
    public Task<IReadOnlyList<ModelInfo>> ListAsync(ModelQuery query, CancellationToken ct) => store.ListModelsAsync(query, ct);

    public Task<ModelInfo?> GetAsync(ModelRef model, CancellationToken ct) => store.GetModelAsync(model, ct);

    public async Task<RefreshResult> RefreshAsync(Guid connectionId, CancellationToken ct)
    {
        var connection = await store.GetConnectionAsync(connectionId, ct)
            ?? throw OtomoException.NotFound("provider_not_found", "The provider connection does not exist.");
        var adapter = adapters.Get(connection.Kind);
        var apiKey = await secrets.RevealApiKeyAsync(connection, ct);

        IReadOnlyList<DiscoveredModel> discovered;
        try
        {
            discovered = await adapter.DiscoverModelsAsync(connection, apiKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OtomoException)
        {
            throw adapter.Classify(ex);
        }

        var now = time.GetUtcNow();
        // The key's credit (spec 28 §6.10): best effort, a failed read leaves the last one.
        try
        {
            if (await adapter.ReadBalanceAsync(connection, apiKey, now, ct) is { } balance)
            {
                await store.SaveBalanceAsync(connectionId, balance, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogInformation(ex, "Reading the balance of connection {ConnectionId} failed", connectionId);
        }
        var existing = (await store.ListModelsAsync(new ModelQuery(connectionId, IncludeHidden: true), ct)).ToDictionary(m => m.ModelId, StringComparer.Ordinal);
        var changed = new List<ModelInfo>();
        int added = 0, updated = 0, removed = 0;
        foreach (var model in discovered.DistinctBy(m => m.ModelId, StringComparer.Ordinal))
        {
            var match = known.Match(connection.Kind, model.ModelId);
            if (existing.Remove(model.ModelId, out var row))
            {
                var unhide = row.Hidden && row.Source == ModelInfoSource.Discovered; // it was hidden because it had disappeared
                if (unhide)
                {
                    row.Hidden = false;
                }
                if (ModelInfoMerger.Apply(row, model, match, now) || unhide)
                {
                    updated++;
                }
                changed.Add(row);
            }
            else
            {
                row = new ModelInfo { ConnectionId = connectionId, ModelId = model.ModelId, Source = ModelInfoSource.Discovered };
                ModelInfoMerger.Apply(row, model, match, now);
                changed.Add(row);
                added++;
            }
        }
        // Gone from discovery: hidden, not deleted, because agents may still reference them. Manual rows are the
        // user's (often models a server cannot list) and stay as they are.
        foreach (var gone in existing.Values.Where(m => !m.Hidden && m.Source != ModelInfoSource.Manual))
        {
            gone.Hidden = true;
            changed.Add(gone);
            removed++;
        }
        await store.SaveModelsAsync(connectionId, changed, ct);
        logger.LogInformation("Refreshed models of connection {ConnectionId}: {Added} added, {Updated} updated, {Removed} removed",
            connectionId, added, updated, removed);
        return new RefreshResult(added, updated, removed);
    }
}

/// <summary>The registered adapters by kind.</summary>
public sealed class ProviderAdapters(IEnumerable<IProviderAdapter> adapters)
{
    private readonly Dictionary<ProviderKind, IProviderAdapter> _byKind = adapters.ToDictionary(a => a.Kind);

    public bool IsAvailable(ProviderKind kind) => _byKind.ContainsKey(kind);

    public IProviderAdapter Get(ProviderKind kind) =>
        _byKind.TryGetValue(kind, out var adapter)
            ? adapter
            : throw OtomoException.Validation("provider_kind_unavailable", $"The provider kind {kind} is not available on this server.");
}

/// <summary>Reveals a connection's API key from the secret store (purpose <c>provider:&lt;id&gt;</c>, spec 04 §6.1).</summary>
public sealed class ProviderSecrets(ISecretStore secrets)
{
    public async Task<string> RevealApiKeyAsync(ProviderConnection connection, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.ApiKeySecretId is { } secretId ? await secrets.RevealAsync(secretId, $"provider:{connection.Id}", ct) : "";
    }
}
