using Microsoft.Extensions.Logging;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Lifecycle;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared;

/// <summary>
/// The page of the app's window (spec 21 §5.2, §6.2, §7).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The profile store chooses the profile to start with (spec 21 §6.2, NA-07): the last active remote profile, or
/// on desktop the embedded server (<c>local</c>), on mobile none.</item>
/// <item>Embedded server (desktop, a head registered <see cref="EmbeddedServerManager"/>): the splash, then the server's
/// start; once it runs, the bundled SPA, which finds the server through <c>getConnection</c>. While the server restarts
/// after a crash the SPA stays (it reconnects to the same port); if the port changed, the SPA is loaded again. A server
/// that gave up shows the error screen with "Restart" and "Open data folder".</item>
/// <item>A remote profile, or none (mobile first run): the bundled SPA at once, which connects to that server, or opens
/// <c>/connect</c> without one. The embedded server is not started.</item>
/// <item>When the active profile changes (switch, pairing, removing the active profile), the SPA is loaded again from
/// the bundled origin with the new connection; switching to <c>local</c> starts the embedded server first.</item>
/// <item>The app lock (spec 21 §6.6, D43): before anything else the page asks <see cref="AppLock"/> for its fresh-start
/// decision. While locked, and while in the background with the lock on, the lock screen replaces whatever the page
/// shows (the web view keeps running behind it, so the SPA resyncs); on unlock the page shows it again.</item>
/// <item>A head without a web host yet (macOS, until its <c>WebViewBridgeHost</c> exists) shows a placeholder.</item>
/// </list>
/// </remarks>
public sealed partial class MainPage : ContentPage
{
    private static readonly TimeSpan SplashRefresh = TimeSpan.FromMilliseconds(500);

    private readonly ILogger<MainPage> _logger;
    private readonly IOtomoWebHost? _webHost;
    private readonly EmbeddedServerManager? _server;
    private readonly IFolderLauncher? _folders;
    private readonly ServerProfileStore? _profiles;
    private readonly AppLock? _appLock;
    private AppLockView? _lockView;
    // UI thread only: what the page shows when it is not covered by the lock screen.
    private View? _shown;
    private bool _covered;
    // The app has one window with this page; leaving it (closing the window) cancels what still runs for it.
    private readonly CancellationToken _lifetime;
    private EmbeddedServerSplashView? _splash;
    private EmbeddedServerErrorView? _error;
    private Uri? _loadedServer;
    private bool _started;
    // UI thread only: the profile the page shows. Until the store has chosen, the splash (desktop) or the web view.
    private ActiveProfileKind _active = ActiveProfileKind.None;

    public MainPage(INativePlatform platform, ILogger<MainPage> logger, IOtomoWebHost? webHost = null,
        EmbeddedServerManager? server = null, IFolderLauncher? folders = null, ServerProfileStore? profiles = null,
        AppLock? appLock = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _webHost = webHost;
        _server = server;
        _folders = folders;
        _profiles = profiles;
        _appLock = appLock;
        Title = "otomo";
        if (webHost is null)
        {
            Content = Placeholder(platform);
            return;
        }
        var lifetime = new CancellationTokenSource();
        _lifetime = lifetime.Token;
        // Mobile: nothing until the startup profile is known. A web view shown now loads the page at once (HybridWebView
        // does by itself), before the profile store has set the connection, so its CSP would admit no server and a link
        // the app was started with would go to a page that is then replaced (first run on Android, spec 21 §9.1).
        Show(server is null ? new ContentView() : Splash());
        Loaded += (_, _) => Start();
        Unloaded += (_, _) => lifetime.Cancel();
    }

    private void Start()
    {
        if (_started)
        {
            return;
        }
        _started = true;
        if (_server is not null)
        {
            _server.StateChanged += (_, _) => Dispatcher.Dispatch(ShowServerState);
        }
        if (_profiles is not null)
        {
            _profiles.ActiveProfileChanged += (_, e) => Dispatcher.Dispatch(() => ShowProfile(e.Kind));
        }
        if (_appLock is not null)
        {
            _appLock.StateChanged += (_, _) => Dispatcher.Dispatch(ShowLock);
        }
        _ = StartAsync();
    }

    private async Task StartAsync()
    {
        if (_appLock is not null)
        {
            try
            {
                if (await _appLock.InitializeAsync(_lifetime) == AppLockState.Locked)
                {
                    _ = _appLock.UnlockAsync(automatic: true, _lifetime);
                }
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The lock stays undecided (links wait, acting calls are refused); the app still starts.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogLockFailed(_logger, e);
            }
        }
        var kind = _server is null ? ActiveProfileKind.None : ActiveProfileKind.Local;
        if (_profiles is not null)
        {
            try
            {
                kind = await _profiles.ActivateStartupProfileAsync(_lifetime);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // The app starts with the default profile rather than not at all.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogProfilesFailed(_logger, e);
            }
        }
        Dispatcher.Dispatch(() => ShowProfile(kind));
    }

    /// <summary>Shows the profile the store made active. On the UI thread.</summary>
    private void ShowProfile(ActiveProfileKind kind)
    {
        if (_lifetime.IsCancellationRequested || _webHost is null)
        {
            return;
        }
        _active = kind;
        _loadedServer = null;
        if (kind == ActiveProfileKind.Local && _server is not null)
        {
            ShowServerState();
            _ = StartLocalAsync();
            return;
        }
        // A remote profile, or none (the SPA opens /connect): the bundled SPA with the active connection.
        Show(_webHost.View);
        _ = LoadSpaAsync();
    }

    private async Task StartLocalAsync()
    {
        await StartServerAsync();
        // A server that already runs (a switch back to local) reports no state change: show it here.
        Dispatcher.Dispatch(ShowServerState);
    }

    private async Task StartServerAsync()
    {
        try
        {
            await _server!.StartAsync(_lifetime);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // The manager reports failures through its state; anything else is logged, never thrown into the UI.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogStartFailed(_logger, e);
        }
    }

    /// <summary>Shows what the server's state asks for. On the UI thread.</summary>
    private void ShowServerState()
    {
        if (_lifetime.IsCancellationRequested || _server is null || _webHost is null || _active != ActiveProfileKind.Local)
        {
            return;
        }
        switch (_server.State)
        {
            case EmbeddedServerState.Running:
                Show(_webHost.View);
                if (_server.BaseUrl != _loadedServer)
                {
                    _loadedServer = _server.BaseUrl;
                    _ = LoadSpaAsync();
                }
                break;
            case EmbeddedServerState.Crashed:
                Show(Error());
                _error!.Show(_server.Failure, _server.RecentOutput);
                break;
            default:
                // Starting: the splash before the SPA was shown; after that the SPA stays while the server restarts.
                if (_loadedServer is null)
                {
                    Show(Splash());
                }
                break;
        }
    }

    /// <summary>Shows <paramref name="view"/>, or keeps it for later while the lock screen covers the page. On the UI thread.</summary>
    private void Show(View view)
    {
        _shown = view;
        if (!_covered)
        {
            Content = view;
        }
    }

    /// <summary>Covers the page with the lock screen, or shows it again, as <see cref="AppLock"/> says. On the UI thread.</summary>
    private void ShowLock()
    {
        if (_appLock is null || _lifetime.IsCancellationRequested)
        {
            return;
        }
        var state = _appLock.State;
        var cover = state == AppLockState.Locked || (state == AppLockState.Background && _appLock.IsEnabled);
        if (cover)
        {
            if (_lockView is null)
            {
                _lockView = new AppLockView();
                _lockView.UnlockRequested += (_, _) => _ = _appLock.UnlockAsync(automatic: false, _lifetime);
            }
            _lockView.Show(state == AppLockState.Locked);
            _covered = true;
            Content = _lockView;
        }
        else if (_covered)
        {
            _covered = false;
            Content = _shown;
        }
    }

    private EmbeddedServerSplashView Splash()
    {
        if (_splash is null)
        {
            _splash = new EmbeddedServerSplashView();
            _ = RefreshSplashAsync(_splash);
        }
        return _splash;
    }

    /// <summary>Shows the server's last lines on the splash while it is on screen.</summary>
    private async Task RefreshSplashAsync(EmbeddedServerSplashView splash)
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                if (ReferenceEquals(Content, splash) && _server is not null)
                {
                    splash.ShowOutput(_server.RecentOutput);
                }
                await Task.Delay(SplashRefresh, _lifetime);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private EmbeddedServerErrorView Error()
    {
        if (_error is null)
        {
            _error = new EmbeddedServerErrorView();
            _error.RestartRequested += (_, _) =>
            {
                _loadedServer = null;
                Show(Splash());
                _ = StartServerAsync();
            };
            _error.OpenDataFolderRequested += async (_, _) =>
            {
                try
                {
                    await _folders!.OpenFolderAsync(_server!.DataDirectory, _lifetime);
                }
#pragma warning disable CA1031 // An event handler must not throw.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    LogOpenFolderFailed(_logger, e);
                }
            };
        }
        return _error;
    }

    private async Task LoadSpaAsync()
    {
        try
        {
            await _webHost!.LoadAsync(WebHostSource.BundledSpa, _lifetime);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // An event handler must not throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogLoadFailed(_logger, e);
        }
    }

    private static VerticalStackLayout Placeholder(INativePlatform platform) => new()
    {
        Spacing = 8,
        HorizontalOptions = LayoutOptions.Center,
        VerticalOptions = LayoutOptions.Center,
        Children =
        {
            new Label { Text = "otomo", FontSize = 32, HorizontalTextAlignment = TextAlignment.Center },
            new Label { Text = platform.Name, HorizontalTextAlignment = TextAlignment.Center, AutomationId = "platform" },
        },
    };

    [LoggerMessage(Level = LogLevel.Error, Message = "The web host could not load the SPA")]
    private static partial void LogLoadFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Starting the embedded server failed")]
    private static partial void LogStartFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Choosing the server profile to start with failed")]
    private static partial void LogProfilesFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The app lock could not decide at start")]
    private static partial void LogLockFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening the data folder failed")]
    private static partial void LogOpenFolderFailed(ILogger logger, Exception exception);
}
