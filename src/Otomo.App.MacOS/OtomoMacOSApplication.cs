using AppKit;
using Foundation;
using Microsoft.Maui.Platforms.MacOS.Platform;
using Otomo.App.Shared.EmbeddedServer;

namespace Otomo.App.MacOS;

[Register("OtomoMacOSApplication")]
public sealed class OtomoMacOSApplication : MacOSMauiApplication
{
    private int _quitting;

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    /// <summary>The app has one window; closing it quits the app, as on Windows and Linux.</summary>
    public override bool ApplicationShouldTerminateAfterLastWindowClosed(NSApplication sender) => true;

    /// <summary>
    /// Quits the embedded server (spec 21 §5.4) before the process ends: the shutdown request, up to 30 s, then kill. AppKit
    /// waits (<see cref="NSApplicationTerminateReply.Later"/>) until <see cref="EmbeddedServerManager.QuitAsync"/> is done.
    /// </summary>
    public override NSApplicationTerminateReply ApplicationShouldTerminate(NSApplication sender)
    {
        ArgumentNullException.ThrowIfNull(sender);
        if (Services?.GetService<EmbeddedServerManager>() is not { } server)
        {
            return NSApplicationTerminateReply.Now;
        }
        if (Interlocked.Exchange(ref _quitting, 1) == 0)
        {
            _ = Task.Run(async () =>
            {
                using var timeout = new CancellationTokenSource(EmbeddedServerManager.ShutdownTimeout + TimeSpan.FromSeconds(15));
                try
                {
                    await server.QuitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Out of time: the process ends anyway, and a server started with --parent-pid follows within 2 s.
                }
                sender.BeginInvokeOnMainThread(() => sender.ReplyToApplicationShouldTerminate(true));
            });
        }
        return NSApplicationTerminateReply.Later;
    }
}
