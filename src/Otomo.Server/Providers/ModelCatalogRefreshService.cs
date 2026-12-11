using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Persistence.Startup;
using Otomo.Providers;

namespace Otomo.Server.Providers;

/// <summary>Refreshes the models of every enabled connection once a day (spec 04 §6.4).</summary>
internal sealed class ModelCatalogRefreshService(
    IServiceScopeFactory scopes,
    DatabaseInitializer database,
    IModelClientFactory clients,
    TimeProvider time,
    ILogger<ModelCatalogRefreshService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Wait for the database, and do not refresh right at startup: connections were refreshed when created.
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (database.IsReady)
            {
                await RefreshAllAsync(stoppingToken);
            }
        }
    }

    public async Task RefreshAllAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IProviderStore>();
        var catalog = scope.ServiceProvider.GetRequiredService<IModelCatalog>();
        foreach (var connection in await store.ListEnabledConnectionsAsync(ct))
        {
            try
            {
                await catalog.RefreshAsync(connection.Id, ct);
                clients.Evict(connection.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Daily model refresh failed for connection {ConnectionId}", connection.Id);
            }
        }
    }
}
