using Otomo.App.Shared;
using Otomo.App.Shared.WebHost;
#if ANDROID || IOS
using Otomo.App.Shared.Platform;
using ZXing.Net.Maui.Controls;
#endif

namespace Otomo.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder()
            .UseMauiApp<Shared.App>()
#if ANDROID
            .AddOtomoApp<AndroidPlatform>()
#elif IOS
            .AddOtomoApp<IosPlatform>()
#elif WINDOWS
            .AddOtomoApp<WindowsPlatform>()
#endif
            // D37 expects HybridWebView on Android, iOS and Windows; not run on any of them yet (spec 21 §9.1).
            .AddOtomoWebHost<HybridWebViewHost>();
#if WINDOWS
        // The embedded server (spec 21 §5.4) in %LOCALAPPDATA%\otomo; Program quits it after the last window (D62).
        builder.AddOtomoEmbeddedServer<WindowsAppDataFolder>();
        // App updates (spec 24, D68): the installer and portable zip update themselves; the MSIX is Windows' to update.
#if OTOMO_MSIX
        builder.AddOtomoAppUpdates<Otomo.App.WinUI.WindowsAppQuitter>(Otomo.App.Shared.Updates.AppUpdateOptions.FromBuild(managedElsewhere: true));
#else
        builder.AddOtomoAppUpdates<Otomo.App.WinUI.WindowsAppQuitter>();
#endif
#endif
#if ANDROID || IOS
        // The camera QR scanner for pairing (spec 21 NA-07); the desktop heads keep NoQrCodeScanner.
        builder.UseBarcodeReader();
        builder.Services.AddSingleton<IQrCodeScanner, ZxingQrCodeScanner>();
#endif
#if ANDROID
        // The app lock's prompt (spec 21 §6.6, D43); iOS gets its own with NA-09's iOS part, Windows has none.
        builder.Services.AddSingleton<IDeviceAuthenticator, AndroidDeviceAuthenticator>();
        // Local notifications with the POST_NOTIFICATIONS question on the next return to the foreground (NA-08). The badge
        // stays NoAppBadge: Android has no badge API; launchers show a dot (some a count) for posted notifications.
        builder.Services.AddSingleton<INotificationPermission, AndroidNotificationPermission>();
        builder.Services.AddSingleton<NotificationPermissionGate>();
        builder.Services.AddSingleton<ILocalNotifications, AndroidLocalNotifications>();
        // The status and navigation bars follow the page's background (spec 26 §6.7).
        builder.Services.AddSingleton<IThemeColor, AndroidThemeColor>();
        // The bundled SPA's origin is https://0.0.0.1; a server paired over http:// to a private address (D41, NA-11) is
        // mixed content, which the WebView blocks by default. The CSP's connect-src still admits only the active server (D50).
        Microsoft.Maui.Handlers.HybridWebViewHandler.Mapper.AppendToMapping("OtomoMixedContent", (handler, _) =>
            handler.PlatformView.Settings.MixedContentMode = Android.Webkit.MixedContentHandling.AlwaysAllow);
        // Voice input (spec 29 SP-09): the microphone for the SPA's own origins, after Android's RECORD_AUDIO permission.
        Microsoft.Maui.Handlers.HybridWebViewHandler.Mapper.AppendToMapping("OtomoMicrophone", (handler, _) =>
        {
            var connection = handler.MauiContext!.Services.GetRequiredService<Otomo.App.Shared.Profiles.ActiveConnection>();
            handler.PlatformView.SetWebChromeClient(new AndroidMicrophoneChromeClient(
                new WebNavigationPolicy(HybridWebViewHost.BundledOrigin, () => connection.ServerOrigin)));
        });
#endif
        return builder.Build();
    }
}
