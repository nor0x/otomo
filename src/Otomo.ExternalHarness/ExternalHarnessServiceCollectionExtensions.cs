using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Durable;
using Otomo.Runtime.Threads;

namespace Otomo.ExternalHarness;

public static class ExternalHarnessServiceCollectionExtensions
{
    /// <summary>
    /// Registers external CLI agents (spec 08): the Claude Code and Codex adapters, status checks, the install action and the external run task (<c>otomo.external-run</c>), which the router
    /// starts through <see cref="IExternalRunStarter"/>.
    /// The host also needs <c>ISandboxManager</c> and the runtime (<c>AddOtomoRuntime</c>).
    /// </summary>
    public static IServiceCollection AddOtomoExternalHarness(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IExternalCliAdapter, ClaudeCodeAdapter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IExternalCliAdapter, CodexAdapter>());
        services.TryAddSingleton<ExternalCliAdapters>();
        services.TryAddSingleton<ExternalCliStatusCache>();
        services.TryAddScoped<ExternalCliStatusService>();
        services.AddDurableTask<ExternalCliRunTaskDefinition, ExternalRunState>();
        services.TryAddSingleton<IExternalRunStarter, ExternalRunStarter>();
        return services;
    }
}
