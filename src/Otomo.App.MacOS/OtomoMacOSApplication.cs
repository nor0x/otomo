using Foundation;
using Microsoft.Maui.Platforms.MacOS.Platform;

namespace Otomo.App.MacOS;

[Register("OtomoMacOSApplication")]
public sealed class OtomoMacOSApplication : MacOSMauiApplication
{
    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
