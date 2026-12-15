using Microsoft.Maui.Platforms.MacOS.Hosting;
using Otomo.App.Shared;

namespace Otomo.App.MacOS;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder()
        .UseMauiAppMacOS<Shared.App>()
        .AddOtomoApp<MacOSPlatform>()
        .Build();
}
