using Microsoft.Extensions.Logging;
using Microsoft.Maui.Platforms.Linux.Gtk4.Hosting;
using Otomo.App.Shared;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Platform;

namespace Otomo.App.Linux;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder()
            .UseMauiAppLinuxGtk4<Shared.App>()
            .AddOtomoApp<LinuxPlatform>()
            .AddOtomoWebHost<WebViewBridgeHost>()
            .AddOtomoEmbeddedServer<LinuxAppDataFolder>()
            // App updates (spec 24, D68): the AppImage replaces itself; a publish folder or debug run is notInstalled.
            .AddOtomoAppUpdates<GtkAppQuitter>();
        // The embedded server (spec 21 §5.4) uses the shared process launcher, which is plain .NET on every desktop; the
        // head gives the XDG data folder and quits the server when the app quits (Program.Main).
        // Linux has no standard badge API (D37) and no QR scanner (desktop): both do nothing, for good.
        builder.Services.AddSingleton<IAppBadge, NoAppBadge>();
        builder.Services.AddSingleton<IQrCodeScanner, NoQrCodeScanner>();
        // NA-08 (D42): the GTK4 backend has no MAUI Essentials, so notifications, the launchers, sharing and the file
        // dialog go through GLib and GTK.
        builder.Services.AddSingleton<ILocalNotifications, GioLocalNotifications>();
        builder.Services.AddSingleton<IExternalLauncher, GtkExternalLauncher>();
        builder.Services.AddSingleton<IFolderLauncher, GtkFolderLauncher>();
        builder.Services.AddSingleton<IShareSheet, LinuxShareSheet>();
        builder.Services.AddSingleton<INativeFilePicker, GtkFilePicker>();
        // Server profiles (NA-07, D41): the GTK4 backend has no MAUI Essentials, so device tokens go to the Secret Service
        // through libsecret (never to a file), and the profiles to preferences.json in the app-data folder.
        builder.Services.AddSingleton<ISecureTokenStore, LinuxSecretStore>();
        builder.Services.AddSingleton<ILocalPreferences>(sp => new JsonFilePreferences(
            Path.Combine(sp.GetRequiredService<IAppDataFolder>().Path, JsonFilePreferences.FileName), sp.GetRequiredService<IEmbeddedServerFiles>()));
        builder.Logging.AddProvider(new StandardErrorLoggerProvider(LogLevel.Information));
        return builder.Build();
    }
}
