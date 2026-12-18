using System.Runtime.InteropServices;
using Microsoft.Maui.Platforms.Linux.Gtk4.Platform;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Linux;

/// <summary>The GTK4 entry point. The application ID is the head's <c>ApplicationId</c> (assembly metadata).</summary>
public sealed class Program : GtkMauiApplication
{
    // GLib's default priority (G_PRIORITY_DEFAULT).
    private const int DefaultPriority = 0;

    private static volatile bool s_started;
    private static string? s_startupLink;

    /// <summary>Packaging installs the <c>.desktop</c> file with the <c>otomo://</c> handler (spec 21 §9.1, NA-10).</summary>
    protected override bool CreateDesktopEntry => false;

    protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();

    protected override void OnStarted()
    {
        base.OnStarted();
        // Deep links and clicked notifications (spec 21 §6.5, D42): the actions, and the link the app was started with.
        if (GtkThread.Application is { } app && Services?.GetService<DeepLinkRouter>() is { } router)
        {
            LinuxDeepLinks.AddActions(app, router, s_startupLink);
        }
        s_started = true;
    }

    /// <summary>
    /// Runs the GTK application until its window is closed or it is asked to quit (<c>SIGTERM</c>, <c>SIGINT</c>), then
    /// quits the embedded server (spec 21 §5.4) before the process ends. Started with an <c>otomo://</c> link while
    /// another instance runs, it hands the link to that instance and ends at once (<see cref="LinuxDeepLinks"/>).
    /// </summary>
    public static void Main(string[] args)
    {
        // Velopack's hooks first (spec 24 §3); a downloaded update waits for "Restart to update".
        Otomo.App.Shared.Updates.AppUpdateStartup.Run();
        // GirCore finds the native GLib and GIO libraries once their modules are initialised; the backend does it later.
        Gio.Module.Initialize();
        s_startupLink = LinuxDeepLinks.TakeLink(ref args, out var hadLink);
        if (hadLink && s_startupLink is null)
        {
            Console.Error.WriteLine("otomo: ignored an otomo:// link the app does not open.");
        }
        if (hadLink && LinuxDeepLinks.IsRunning(LinuxDeepLinks.ApplicationId))
        {
            // The link is for the running instance; a refused one is not sent anywhere.
            var sent = s_startupLink is not null && LinuxDeepLinks.ForwardToRunningInstance(LinuxDeepLinks.ApplicationId, s_startupLink);
            Environment.ExitCode = sent ? 0 : 2;
            return;
        }
        // Notifications show the application's name, not the process name (D37).
        GLib.Functions.SetApplicationName("otomo");
        var program = new Program();
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Quit);
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Quit);
        program.Run(args);
        if (program.Services?.GetService<EmbeddedServerManager>() is { } server)
        {
            // Off the GTK thread, whose main loop has ended: the shutdown request, up to 30 s, then kill.
            using var timeout = new CancellationTokenSource(EmbeddedServerManager.ShutdownTimeout + TimeSpan.FromSeconds(15));
            try
            {
                Task.Run(() => server.QuitAsync(timeout.Token)).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                // Out of time: the process ends anyway, and a server started with --parent-pid follows within 2 s.
            }
        }
    }

    /// <summary>
    /// A quit signal ends the GTK main loop, so <see cref="Main"/> goes on as after the window is closed. Before the GTK
    /// application runs the signal keeps its default (the process ends; <c>--parent-pid</c> stops a server).
    /// </summary>
    private static void Quit(PosixSignalContext context)
    {
        if (!s_started)
        {
            return;
        }
        context.Cancel = true;
        GLib.Functions.IdleAdd(DefaultPriority, () =>
        {
            Gio.Application.GetDefault()?.Quit();
            return false;
        });
    }
}
