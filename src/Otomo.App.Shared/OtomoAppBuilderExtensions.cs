using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Files;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.Updates;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared;

public static class OtomoAppBuilderExtensions
{
    /// <summary>
    /// Registers the shared app services. A head calls it after its backend's <c>UseMauiApp…&lt;App&gt;()</c> and passes
    /// its implementation of the platform services, then registers its web host with <see cref="AddOtomoWebHost{THost}"/>.
    /// Platform services a head does not register get the shared defaults: MAUI Essentials' launcher, share sheet and
    /// file picker (<see cref="EssentialsExternalLauncher"/>, <see cref="EssentialsShareSheet"/>,
    /// <see cref="EssentialsFilePicker"/>), and <see cref="LocalNotificationsStub"/>, <see cref="NoAppBadge"/>,
    /// <see cref="NoQrCodeScanner"/> and <see cref="NoDeviceAuthenticator"/> (no app lock), which do nothing (spec 21 §9.1 says which task replaces each). A head registers its
    /// own with <c>AddSingleton</c>, before or after this call: the last registration wins. Server profiles
    /// (<see cref="ServerProfileStore"/>, NA-07) keep their data in MAUI Essentials' <c>Preferences</c> and
    /// <c>SecureStorage</c> (<see cref="EssentialsPreferences"/>, <see cref="EssentialsSecureStorage"/>) unless the head
    /// registers its own <see cref="ILocalPreferences"/> and <see cref="ISecureTokenStore"/> (the GTK4 head has no
    /// Essentials, D41).
    /// </summary>
    public static MauiAppBuilder AddOtomoApp<TPlatform>(this MauiAppBuilder builder)
        where TPlatform : class, INativePlatform
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddSingleton<INativePlatform, TPlatform>();
        builder.Services.TryAddSingleton<IExternalLauncher>(_ => new EssentialsExternalLauncher(Launcher.Default));
        builder.Services.TryAddSingleton<ILocalNotifications, LocalNotificationsStub>();
        builder.Services.TryAddSingleton<IAppBadge, NoAppBadge>();
        builder.Services.TryAddSingleton<IThemeColor, NoThemeColor>();
        builder.Services.TryAddSingleton<INativeFilePicker>(_ => new EssentialsFilePicker(FilePicker.Default, DeviceInfo.Current.Platform));
        builder.Services.TryAddSingleton<IShareSheet>(_ => new EssentialsShareSheet(Share.Default));
        builder.Services.TryAddSingleton<IQrCodeScanner, NoQrCodeScanner>();
        builder.Services.TryAddSingleton<IDeviceAuthenticator, NoDeviceAuthenticator>();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IDesktopSettings, NoDesktopSettings>();
        // App updates (spec 24): only desktop heads that call AddOtomoAppUpdates replace this.
        builder.Services.TryAddSingleton<IAppUpdates, NoAppUpdates>();
        builder.Services.TryAddSingleton<ILocalPreferences>(_ => new EssentialsPreferences(Preferences.Default));
        builder.Services.TryAddSingleton<ISecureTokenStore>(_ => new EssentialsSecureStorage(SecureStorage.Default));
        builder.Services.TryAddSingleton<IServerPairingClient>(sp => new ServerPairingClient(
            ServerPairingClient.CreateHttpClient(), sp.GetRequiredService<INativePlatform>(), sp.GetRequiredService<ILogger<ServerPairingClient>>()));
        builder.Services.AddSingleton<ServerProfileStore>();
        builder.Services.AddSingleton<IServerProfiles>(sp => sp.GetRequiredService<ServerProfileStore>());
        builder.Services.AddSingleton(sp => new ServerFileUploader(
            ServerFileUploader.CreateHttpClient(), sp.GetRequiredService<INativePlatform>(), sp.GetRequiredService<ILogger<ServerFileUploader>>()));
        builder.Services.AddSingleton(sp => new ServerFileDownloader(
            ServerFileDownloader.CreateHttpClient(), sp.GetRequiredService<INativePlatform>(), sp.GetRequiredService<ILogger<ServerFileDownloader>>()));
        builder.Services.AddSingleton<ActiveConnection>();
        // The frame route of the web hosts (D73): sandboxed frames from the active server, fetched with its token.
        builder.Services.AddSingleton(sp => new NativeFrames(
            NativeFrames.CreateHttpClient(), sp.GetRequiredService<ActiveConnection>(), sp.GetRequiredService<INativePlatform>(), sp.GetRequiredService<ILogger<NativeFrames>>()));
        // Resume and the app lock (spec 21 §6.4, §6.6, NA-09, D43, D44): App attaches the lifecycle to its window.
        builder.Services.AddSingleton<AppLock>();
        builder.Services.AddSingleton<AppLifecycle>();
        // Deep links and clicked notifications (spec 21 §6.5, D42): every head hands its otomo:// links to the router.
        builder.Services.AddSingleton<DeepLinkRouter>();
        builder.Services.AddSingleton<NativeBridgeTarget>();
        builder.Services.AddSingleton<NativeBridgeDispatcher>();
        builder.Services.AddTransient<MainPage>();
        return builder;
    }

    /// <summary>
    /// Desktop heads only (D2): registers <see cref="EmbeddedServerManager"/>, which <see cref="MainPage"/> starts before it
    /// loads the SPA (spec 21 §5.4, §6.2), with the head's app-data folder. The process launcher, HTTP client, files and
    /// ports get the shared implementations unless the head registered its own; "Open data folder" gets
    /// <see cref="ProcessFolderLauncher"/> (Windows, macOS) unless the head registered its own (Linux). Mobile heads never call it: without the manager no server starts.
    /// It must come before the first resolution of <see cref="ServerProfileStore"/> (any time before <c>Build()</c>).
    /// </summary>
    public static MauiAppBuilder AddOtomoEmbeddedServer<TAppData>(this MauiAppBuilder builder)
        where TAppData : class, IAppDataFolder
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
        {
            throw new PlatformNotSupportedException("Mobile apps never host the server (D2).");
        }
        builder.Services.AddSingleton<IAppDataFolder, TAppData>();
        builder.Services.TryAddSingleton<IServerProcessLauncher, ProcessServerLauncher>();
        builder.Services.TryAddSingleton<IEmbeddedServerClient>(_ => new EmbeddedServerClient(EmbeddedServerClient.CreateHttpClient()));
        builder.Services.TryAddSingleton<IEmbeddedServerFiles, EmbeddedServerFiles>();
        builder.Services.TryAddSingleton<ILoopbackPorts, LoopbackPorts>();
        builder.Services.TryAddSingleton<IFolderLauncher, ProcessFolderLauncher>();
        builder.Services.AddSingleton<EmbeddedServerManager>();
        // Desktop settings in Settings → This device (NA-11, D48, D49): replace the mobile default.
        builder.Services.TryAddSingleton<INetworkAddresses, SystemNetworkAddresses>();
        builder.Services.AddSingleton<IDesktopSettings>(sp => new EmbeddedDesktopSettings(
            sp.GetRequiredService<EmbeddedServerManager>(), sp.GetRequiredService<INetworkAddresses>()));
        // The profile "local" (spec 21 §4): the profile store releases it when a remote profile becomes active.
        builder.Services.AddSingleton<ILocalServerControl>(sp => sp.GetRequiredService<EmbeddedServerManager>());
        return builder;
    }

    /// <summary>
    /// Desktop heads only (spec 24, D68): app updates with Velopack. Needs <see cref="AddOtomoEmbeddedServer{TAppData}"/>
    /// (the server is stopped before an update) and <see cref="AppUpdateStartup.Run"/> first in the head's <c>Main</c>.
    /// <typeparamref name="TQuitter"/> ends the app the way closing its window does. The schedule starts with the app.
    /// </summary>
    public static MauiAppBuilder AddOtomoAppUpdates<TQuitter>(this MauiAppBuilder builder, AppUpdateOptions? options = null)
        where TQuitter : class, IAppQuitter
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (OperatingSystem.IsIOS() || OperatingSystem.IsAndroid())
        {
            throw new PlatformNotSupportedException("Mobile apps are updated by their stores (spec 24 §6.1).");
        }
        builder.Services.AddSingleton(options ?? AppUpdateOptions.FromBuild());
        builder.Services.AddSingleton<IAppQuitter, TQuitter>();
        builder.Services.TryAddSingleton<IAppUpdateEngine>(sp => new VelopackUpdateEngine(sp.GetRequiredService<AppUpdateOptions>()));
        builder.Services.AddSingleton<IServerStopForUpdate>(sp => sp.GetRequiredService<EmbeddedServerManager>());
        builder.Services.AddSingleton<AppUpdater>();
        builder.Services.AddSingleton<IAppUpdates>(sp => sp.GetRequiredService<AppUpdater>());
        builder.Services.AddSingleton<IMauiInitializeService, AppUpdateSchedule>();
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

/// <summary>Starts <see cref="AppUpdater"/>'s schedule once the app's services exist (spec 24 §6.2).</summary>
internal sealed class AppUpdateSchedule : IMauiInitializeService
{
    public void Initialize(IServiceProvider services) => services.GetRequiredService<AppUpdater>().Start();
}
