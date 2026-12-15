using Microsoft.Extensions.DependencyInjection.Extensions;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared;

public static class OtomoAppBuilderExtensions
{
    /// <summary>
    /// Registers the shared app services. A head calls it after its backend's <c>UseMauiApp…&lt;App&gt;()</c> and passes
    /// its implementation of the platform services, then registers its web host with <see cref="AddOtomoWebHost{THost}"/>.
    /// Platform services a head does not register yet get the shared stand-ins (<see cref="ExternalLauncherStub"/>).
    /// </summary>
    public static MauiAppBuilder AddOtomoApp<TPlatform>(this MauiAppBuilder builder)
        where TPlatform : class, INativePlatform
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<INativePlatform, TPlatform>();
        builder.Services.TryAddSingleton<IExternalLauncher, ExternalLauncherStub>();
        builder.Services.AddSingleton<ActiveConnection>();
        builder.Services.AddSingleton<NativeBridgeTarget>();
        builder.Services.AddSingleton<NativeBridgeDispatcher>();
        builder.Services.AddTransient<MainPage>();
        return builder;
    }

    /// <summary>Registers the web host D37 assigns to the head's platform (spec 21 §5.2); <see cref="MainPage"/> shows it.</summary>
    public static MauiAppBuilder AddOtomoWebHost<THost>(this MauiAppBuilder builder)
        where THost : class, IOtomoWebHost
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<IOtomoWebHost, THost>();
        return builder;
    }
}
