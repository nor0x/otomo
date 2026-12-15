using Otomo.App.Shared;
using Otomo.App.Shared.WebHost;

namespace Otomo.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder()
        .UseMauiApp<Shared.App>()
#if ANDROID
        .AddOtomoApp<AndroidPlatform>()
#elif IOS
        .AddOtomoApp<IosPlatform>()
#elif WINDOWS
        .AddOtomoApp<WindowsPlatform>()
#endif
        // D37 expects HybridWebView on Android, iOS and Windows; not run on any of them yet (spec 21 §9.1).
        .AddOtomoWebHost<HybridWebViewHost>()
        .Build();
}
