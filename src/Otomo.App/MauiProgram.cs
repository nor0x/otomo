using Otomo.App.Shared;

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
        .Build();
}
