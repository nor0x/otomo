using Microsoft.Extensions.Logging;
using Otomo.App.Shared.EmbeddedServer;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared;

/// <summary>
/// The page of the app's window (spec 21 §5.2, §6.2, §7).
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Desktop (a head registered <see cref="EmbeddedServerManager"/>): the splash, then the embedded server's start;
/// once it runs, the bundled SPA, which finds the server through <c>getConnection</c>. While the server restarts after a
/// crash the SPA stays (it reconnects to the same port); if the port changed, the SPA is loaded again. A server that
/// gave up shows the error screen with "Restart" and "Open data folder".</item>
/// <item>Mobile (no manager; mobile never hosts a server, D2): the bundled SPA at once; without an active profile it
/// opens <c>/connect</c> (server profiles: NA-07).</item>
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
    // The app has one window with this page; leaving it (closing the window) cancels what still runs for it.
    private readonly CancellationToken _lifetime;
    private EmbeddedServerSplashView? _splash;
    private EmbeddedServerErrorView? _error;
    private Uri? _loadedServer;
    private bool _started;

    public MainPage(INativePlatform platform, ILogger<MainPage> logger, IOtomoWebHost? webHost = null,
        EmbeddedServerManager? server = null, IFolderLauncher? folders = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _webHost = webHost;
        _server = server;
        _folders = folders;
        Title = "otomo";
        if (webHost is null)
        {
            Content = Placeholder(platform);
            return;
        }
        var lifetime = new CancellationTokenSource();
        _lifetime = lifetime.Token;
        Content = server is null ? webHost.View : Splash();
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
        if (_server is null)
        {
            _ = LoadSpaAsync();
            return;
        }
        _server.StateChanged += (_, _) => Dispatcher.Dispatch(ShowServerState);
        ShowServerState();
        _ = StartServerAsync();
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
        if (_lifetime.IsCancellationRequested || _server is null || _webHost is null)
        {
            return;
        }
        switch (_server.State)
        {
            case EmbeddedServerState.Running:
                Content = _webHost.View;
                if (_server.BaseUrl != _loadedServer)
                {
                    _loadedServer = _server.BaseUrl;
                    _ = LoadSpaAsync();
                }
                break;
            case EmbeddedServerState.Crashed:
                Content = Error();
                _error!.Show(_server.Failure, _server.RecentOutput);
                break;
            default:
                // Starting: the splash before the SPA was shown; after that the SPA stays while the server restarts.
                if (_loadedServer is null)
                {
                    Content = Splash();
                }
                break;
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
                Content = Splash();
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening the data folder failed")]
    private static partial void LogOpenFolderFailed(ILogger logger, Exception exception);
}
