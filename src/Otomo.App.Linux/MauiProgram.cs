using Microsoft.Extensions.Logging;
using Microsoft.Maui.Platforms.Linux.Gtk4.Hosting;
using Otomo.App.Shared;

namespace Otomo.App.Linux;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder()
            .UseMauiAppLinuxGtk4<Shared.App>()
            .AddOtomoApp<LinuxPlatform>()
            .AddOtomoWebHost<WebViewBridgeHost>();
        builder.Logging.AddProvider(new StandardErrorLoggerProvider(LogLevel.Information));
        return builder.Build();
    }
}
