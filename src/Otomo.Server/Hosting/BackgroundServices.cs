using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Otomo.Persistence.Files;
using Otomo.Persistence.Startup;

namespace Otomo.Server.Hosting;

/// <summary>Runs <see cref="BlobGarbageCollector"/> once a day.</summary>
internal sealed class BlobGarbageCollectionService(IServiceScopeFactory scopes, TimeProvider time, ILogger<BlobGarbageCollectionService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromDays(1), time);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<BlobGarbageCollector>().CollectAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Blob garbage collection failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>
/// Ready once migrations and seeding are done (spec 03 API-12). The durable scheduler (spec 07) adds its own check.
/// </summary>
internal sealed class DatabaseReadyCheck(DatabaseInitializer database) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(database.IsReady ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("Database is not migrated yet."));
}
