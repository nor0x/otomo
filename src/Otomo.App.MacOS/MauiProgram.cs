using Microsoft.Maui.Platforms.MacOS.Essentials;
using Microsoft.Maui.Platforms.MacOS.Hosting;
using Otomo.App.Shared;

namespace Otomo.App.MacOS;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder()
            .UseMauiAppMacOS<Shared.App>()
            // Preferences, SecureStorage, Launcher, Share and FilePicker for the shared Essentials adapters (D61).
            .AddMacOSEssentials()
            .AddOtomoApp<MacOSPlatform>()
            .AddOtomoWebHost<WebViewBridgeHost>()
            // The embedded server (spec 21 §5.4) from Contents/MonoBundle/server/<rid>/ (D61); the application delegate
            // quits it when the app quits.
            .AddOtomoEmbeddedServer<MacOSAppDataFolder>()
            // App updates (spec 24, D68): only the Developer-ID app is a Velopack package; others report notInstalled.
            .AddOtomoAppUpdates<MacOSAppQuitter>();
        builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<BridgeWebView, BridgeWebViewHandler>());
        return builder.Build();
    }
}
