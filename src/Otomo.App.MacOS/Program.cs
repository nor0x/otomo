using System.Runtime.InteropServices;
using AppKit;

namespace Otomo.App.MacOS;

public static class Program
{
    /// <summary>
    /// Runs the AppKit application. <c>SIGTERM</c> and <c>SIGINT</c> ask it to terminate, so they take the same path as
    /// Quit: <see cref="OtomoMacOSApplication.ApplicationShouldTerminate"/> stops the embedded server first.
    /// </summary>
    public static void Main(string[] args)
    {
        // Velopack's hooks first (spec 24 §3).
        Otomo.App.Shared.Updates.AppUpdateStartup.Run();
        NSApplication.Init();
        var app = NSApplication.SharedApplication;
        app.Delegate = new OtomoMacOSApplication();
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Quit);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Quit);
        NSApplication.Main(args);
    }

    private static void Quit(PosixSignalContext context)
    {
        context.Cancel = true;
        var app = NSApplication.SharedApplication;
        app.BeginInvokeOnMainThread(() => app.Terminate(app));
    }
}
