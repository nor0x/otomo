using Microsoft.UI.Dispatching;
using Otomo.App.Shared.EmbeddedServer;

namespace Otomo.App.WinUI;

/// <summary>
/// The Windows entry point, in place of the one XAML generates (<c>DISABLE_XAML_GENERATED_MAIN</c>), so that a second
/// start can hand over to the running app before any window exists, and the embedded server is quit after the last
/// window has closed (D62).
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main()
    {
#if !OTOMO_MSIX
        // Velopack's installer and uninstaller hooks end the process here (spec 24 §6.4); the MSIX is updated by Windows.
        Otomo.App.Shared.Updates.AppUpdateStartup.Run(WindowsProtocolRegistrar.UnregisterIfOurs);
#endif
        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (WindowsActivation.HandOverToRunningInstance())
        {
            return 0;
        }
        Microsoft.UI.Xaml.Application.Start(initialization =>
        {
            var dispatcher = DispatcherQueue.GetForCurrentThread();
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
            WindowsActivation.Dispatcher = dispatcher;
            _ = new App();
        });
        QuitEmbeddedServer();
        return 0;
    }

    /// <summary>
    /// After the XAML application has ended (its last window closed): the shutdown request, up to 30 s, then kill
    /// (spec 21 §5.4), as the Linux head does after its main loop.
    /// </summary>
    private static void QuitEmbeddedServer()
    {
        if (IPlatformApplication.Current?.Services.GetService<EmbeddedServerManager>() is not { } server)
        {
            return;
        }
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
