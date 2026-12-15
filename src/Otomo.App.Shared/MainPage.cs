using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Shared;

/// <summary>
/// The page of the app's window: the web host with the SPA (spec 21 §5.2, §6.2). Until the embedded server manager
/// (NA-05) and server profiles (NA-07) exist, it loads the bundled SPA, which opens <c>/connect</c> because no profile
/// is active. A head without a web host yet (macOS, until its <c>WebViewBridgeHost</c> exists) shows a placeholder
/// with the product name and the platform.
/// </summary>
public sealed partial class MainPage : ContentPage
{
    public MainPage(INativePlatform platform, ILogger<MainPage> logger, IOtomoWebHost? webHost = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(logger);
        Title = "otomo";
        if (webHost is null)
        {
            Content = Placeholder(platform);
            return;
        }
        Content = webHost.View;
        // The app has one window with this page; leaving it (closing the window) cancels a load still running.
        var lifetime = new CancellationTokenSource();
        var loading = false;
        Loaded += async (_, _) =>
        {
            if (loading)
            {
                return;
            }
            loading = true;
            try
            {
                await webHost.LoadAsync(WebHostSource.BundledSpa, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
#pragma warning disable CA1031 // An event handler must not throw; the error screen comes with NA-05.
            catch (Exception e)
#pragma warning restore CA1031
            {
                LogLoadFailed(logger, e);
            }
        };
        Unloaded += (_, _) => lifetime.Cancel();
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
}
