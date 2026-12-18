using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using Otomo.App.Shared.WebHost;
using Windows.ApplicationModel.Activation;

namespace Otomo.App.WinUI;

/// <summary>
/// One app per user (D62). The first process registers the instance key; a later start, with or without an
/// <c>otomo://</c> link, redirects its activation to that process and exits. The running app brings its window forward
/// and hands the link to <see cref="DeepLinkRouter"/>, which checks it (D16, D42) and holds it until the page has loaded.
/// Packaged (MSIX protocol activation) and unpackaged (the link as an argument, <see cref="WindowsProtocolRegistrar"/>)
/// starts go the same way.
/// </summary>
internal static class WindowsActivation
{
    private const string InstanceKey = "io.otomo.app";

    private static string? s_pendingLink;

    /// <summary>The UI thread's queue, set when the XAML application starts.</summary>
    public static DispatcherQueue? Dispatcher { get; set; }

    /// <summary>True when another process is the app: this start was handed to it and this process must end.</summary>
    public static bool HandOverToRunningInstance()
    {
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        var main = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (!main.IsCurrent)
        {
            // The started process may give the foreground away; the running one may not take it by itself.
            _ = NativeMethods.AllowSetForegroundWindow(main.ProcessId);
            // A COM call to the other process: off this STA thread, which pumps messages while it waits.
            Task.Run(() => main.RedirectActivationToAsync(activation).AsTask()).Wait();
            return true;
        }
        s_pendingLink = LinkOf(activation);
        main.Activated += OnActivated;
        return false;
    }

    /// <summary>After the launch: the link the app was started with goes to the router.</summary>
    public static void Launched(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (Interlocked.Exchange(ref s_pendingLink, null) is { } link)
        {
            services.GetService<DeepLinkRouter>()?.Open(link);
        }
    }

    /// <summary>A later start, on a thread of the Windows App SDK.</summary>
    private static void OnActivated(object? sender, AppActivationArguments args)
    {
        var link = LinkOf(args);
        Dispatcher?.TryEnqueue(() =>
        {
            BringToFront();
            if (link is null)
            {
                return;
            }
            if (IPlatformApplication.Current?.Services.GetService<DeepLinkRouter>() is { } router)
            {
                router.Open(link);
            }
            else
            {
                s_pendingLink = link;
            }
        });
    }

    private static string? LinkOf(AppActivationArguments args) => args.Kind switch
    {
        ExtendedActivationKind.Protocol when args.Data is IProtocolActivatedEventArgs protocol =>
            CommandLineLinks.Find((string[])[protocol.Uri.OriginalString], out _),
        ExtendedActivationKind.Launch when args.Data is ILaunchActivatedEventArgs launch =>
            CommandLineLinks.Find(CommandLineLinks.SplitWindows(launch.Arguments), out _),
        _ => null,
    };

    private static void BringToFront()
    {
        if (Microsoft.Maui.Controls.Application.Current?.Windows is not [var first, ..] || first.Handler?.PlatformView is not Microsoft.UI.Xaml.Window window)
        {
            return;
        }
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }
        window.Activate();
    }
}

internal static class NativeMethods
{
    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool AllowSetForegroundWindow(uint processId);
}
