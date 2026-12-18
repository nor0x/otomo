using AppKit;
using Otomo.App.Shared.Updates;

namespace Otomo.App.MacOS;

/// <summary>
/// Terminates the AppKit application on the main thread (spec 24 §6.3), the path of Quit:
/// <see cref="OtomoMacOSApplication.ApplicationShouldTerminate"/> quits the embedded server first.
/// </summary>
public sealed class MacOSAppQuitter : IAppQuitter
{
    public void Quit()
    {
        var app = NSApplication.SharedApplication;
        app.BeginInvokeOnMainThread(() => app.Terminate(app));
    }
}
