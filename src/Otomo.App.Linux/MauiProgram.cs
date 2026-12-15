using Microsoft.Maui.Platforms.Linux.Gtk4.Hosting;
using Otomo.App.Shared;

namespace Otomo.App.Linux;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp() => MauiApp.CreateBuilder()
        .UseMauiAppLinuxGtk4<Shared.App>()
        .AddOtomoApp<LinuxPlatform>()
        .Build();
}
