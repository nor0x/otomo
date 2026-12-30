using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.Persistence;
using Otomo.Persistence.Startup;
using Otomo.Sandbox;
using Otomo.Sandbox.Bridge;
using Otomo.Sandbox.Docker;
using Otomo.Sandbox.Fake;

namespace Otomo.Server.Sandboxes;

public static class SandboxServiceCollectionExtensions
{
    /// <summary>Testing only (spec 09 §9.1): an in-memory sandbox provider for the Playwright suite. Never on outside tests.</summary>
    public const string FakeSandboxKey = "Otomo:Testing:EnableFakeSandbox";

    /// <summary>Folder of transcripts the fake sandbox's emulated CLIs replay (testing only).</summary>
    public const string FakeCliDirKey = "Otomo:Testing:FakeCliDir";

    /// <summary>Sandboxes (spec 09): provider, engine state, manager, bridge, templates, reaper. Hosted services: <see cref="AddOtomoSandboxWorkers"/>.</summary>
    public static IServiceCollection AddOtomoSandboxes(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<Otomo.Server.CliAccounts.CliAccountOptions>().Bind(configuration.GetSection(Otomo.Server.CliAccounts.CliAccountOptions.Section));
        services.AddOptions<SandboxOptions>()
            .Bind(configuration.GetSection(SandboxOptions.Section))
            .Configure<OtomoDataPaths>((o, paths) =>
            {
                if (string.IsNullOrWhiteSpace(o.DataDirectory))
                {
                    o.DataDirectory = paths.Sandboxes;
                }
                // An empty value (e.g. from a compose file's `${OTOMO_SANDBOX_IMAGE:-}`) keeps the default.
                if (string.IsNullOrWhiteSpace(o.BaseImage))
                {
                    o.BaseImage = SandboxOptions.DefaultBaseImage;
                }
            });
        services.TryAddSingleton<SandboxTokenStore>();
        if (configuration.GetValue(FakeSandboxKey, false))
        {
            // With Otomo:Testing:FakeCliDir, external CLI agents' CLIs are emulated with its transcripts (spec 08 EH-10).
            var fakeCli = configuration[FakeCliDirKey];
            services.TryAddSingleton<FakeSandboxProvider>(sp => new FakeSandboxProvider(sp.GetRequiredService<TimeProvider>())
            {
                ConfigureSession = string.IsNullOrEmpty(fakeCli) ? null : session => FakeCliEmulator.Attach(session, fakeCli),
            });
            services.TryAddSingleton<ISandboxProvider>(sp => sp.GetRequiredService<FakeSandboxProvider>());
        }
        else
        {
            services.TryAddSingleton<ISandboxProvider, DockerSandboxProvider>();
        }
        services.TryAddSingleton<SandboxEngine>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IBridgeRoute, PingBridgeRoute>());
        services.TryAddSingleton<BridgeDispatcher>();
        services.TryAddSingleton<BridgeHub>();
        services.TryAddSingleton<SandboxManager>();
        services.TryAddSingleton<Otomo.Server.CliAccounts.CliAccountHelper>();
        services.TryAddSingleton<ISandboxManager>(sp => sp.GetRequiredService<SandboxManager>());
        services.TryAddSingleton<TemplateBuilds>();
        services.TryAddSingleton<SandboxCommands>();
        services.TryAddScoped<SandboxTemplateService>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ISeedContributor, DefaultSandboxTemplateSeed>());
        services.TryAddSingleton<SandboxReaper>();
        return services;
    }

    /// <summary>The engine monitor and the reaper; registered after the startup service so the database is migrated first.</summary>
    public static IServiceCollection AddOtomoSandboxWorkers(this IServiceCollection services)
    {
        services.AddHostedService<SandboxEngineMonitor>();
        services.AddHostedService<SandboxReaperService>();
        services.AddHostedService<SessionSecretFileCleaner>();
        return services;
    }
}
