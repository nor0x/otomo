using Otomo.App.Shared;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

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
#if ANDROID
        // The app lock's prompt (spec 21 §6.6, D43); iOS gets its own with NA-09's iOS part, Windows has none.
        builder.Services.AddSingleton<IDeviceAuthenticator, AndroidDeviceAuthenticator>();
#endif
        return builder.Build();
    }
}
