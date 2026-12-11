using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Otomo.Durable;

public static class DurableServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="DurableHarness"/> (singleton), the <see cref="TaskRegistry"/> and the scheduler hosted service
    /// (spec 07 §5.1). A storage must be registered too (<see cref="IDurableStorage"/>), e.g. with <c>AddEfDurableStorage</c>.
    /// </summary>
    public static IServiceCollection AddOtomoDurable(this IServiceCollection services, Action<DurableHarnessOptions>? configure = null)
    {
        var options = new DurableHarnessOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => new TaskRegistry(sp.GetServices<IDurableTaskRegistration>()));
        services.TryAddSingleton(sp => new DurableHarness(
            sp.GetRequiredService<IDurableStorage>(),
            sp.GetRequiredService<TaskRegistry>(),
            sp.GetRequiredService<DurableHarnessOptions>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<DurableHarness>>(),
            sp.GetServices<IOutboxListener>(),
            sp.GetService<IEphemeralSink>(),
            sp.GetService<IDurableFaultInjector>()));
        services.AddHostedService<DurableSchedulerHostedService>();
        return services;
    }

    /// <summary>Registers a task definition so the scheduler can run its tasks.</summary>
    public static IServiceCollection AddDurableTask<TDefinition, TState>(this IServiceCollection services)
        where TDefinition : TaskDefinition<TState>
        where TState : class
    {
        services.TryAddSingleton<TDefinition>();
        services.AddSingleton<IDurableTaskRegistration>(sp => new DurableTaskRegistration<TState>(sp.GetRequiredService<TDefinition>()));
        return services;
    }

    public static IServiceCollection AddSubmissionRouter<TRouter>(this IServiceCollection services) where TRouter : class, ISubmissionRouter
    {
        services.AddScoped<ISubmissionRouter, TRouter>();
        return services;
    }

    public static IServiceCollection AddInMemoryDurableStorage(this IServiceCollection services)
    {
        services.TryAddSingleton<IDurableStorage>(sp => new InMemoryDurableStorage(sp.GetService<TimeProvider>()));
        return services;
    }
}

/// <summary>Starts the scheduler with the host and stops it (letting running phases give their tasks back) on shutdown.</summary>
public sealed class DurableSchedulerHostedService(DurableHarness harness, DurableHarnessOptions options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        options.AutoStart ? harness.ResumeAsync(cancellationToken) : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => harness.StopAsync(cancellationToken);
}
