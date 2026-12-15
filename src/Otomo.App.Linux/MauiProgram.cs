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
            .AddOtomoEmbeddedServer<LinuxAppDataFolder>();
        // The embedded server (spec 21 §5.4) uses the shared process launcher, which is plain .NET on every desktop; the
        // head gives the XDG data folder and quits the server when the app quits (Program.Main).
        // Linux has no standard badge API (D37) and no QR scanner (desktop): both do nothing, for good. Notifications,
        // the file picker, share and the external launcher keep the shared stand-ins until NA-08 (spec 21 §9.1).
        builder.Services.AddSingleton<IAppBadge, NoAppBadge>();
        builder.Services.AddSingleton<IQrCodeScanner, NoQrCodeScanner>();
        // Server profiles (NA-07, D41): the GTK4 backend has no MAUI Essentials, so device tokens go to the Secret Service
        // through libsecret (never to a file), and the profiles to preferences.json in the app-data folder.
        builder.Services.AddSingleton<ISecureTokenStore, LinuxSecretStore>();
        builder.Services.AddSingleton<ILocalPreferences>(sp => new JsonFilePreferences(
            Path.Combine(sp.GetRequiredService<IAppDataFolder>().Path, JsonFilePreferences.FileName), sp.GetRequiredService<IEmbeddedServerFiles>()));
        builder.Logging.AddProvider(new StandardErrorLoggerProvider(LogLevel.Information));
        return builder.Build();
    }
}
