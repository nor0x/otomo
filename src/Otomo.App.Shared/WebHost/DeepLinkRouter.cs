using Microsoft.Extensions.Logging;

namespace Otomo.App.Shared.WebHost;

/// <summary>
/// Hands deep links (glossary; spec 21 §6.5, D42) to the SPA: every head passes the <c>otomo://</c> links it receives
/// (launch arguments, protocol activation, clicked notifications) to <see cref="Open"/>, which checks them
/// (<see cref="DeepLink.Parse"/>) and sends the route to the page's <c>onDeepLink</c> handlers once the page has loaded.
/// </summary>
/// <remarks>
/// Only the latest link waits while no page is loaded (the splash while the embedded server starts, a reload after a
/// profile switch): a newer link replaces it. The injected script keeps routes until the SPA registers its handler.
/// Logs say what kind of link came, never its content.
/// </remarks>
public sealed partial class DeepLinkRouter
{
    private readonly IOtomoWebHost? _webHost;
    private readonly ILogger<DeepLinkRouter> _logger;
    private readonly Lock _lock = new();
    private string? _pending;

    public DeepLinkRouter(ILogger<DeepLinkRouter> logger, IOtomoWebHost? webHost = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _webHost = webHost;
        if (webHost is not null)
        {
            webHost.PageStateChanged += (_, state) =>
            {
                if (state == WebPageState.Loaded)
                {
                    _ = DeliverAsync();
                }
            };
        }
    }

    /// <summary>The route waiting for the page, if any.</summary>
    public string? Pending
    {
        get
        {
            lock (_lock)
            {
                return _pending;
            }
        }
    }

    /// <summary>Opens <paramref name="link"/> in the SPA if it is a deep link the app accepts; returns whether it did (or will, once the page has loaded).</summary>
    public bool Open(string? link)
    {
        var parsed = DeepLink.Parse(link);
        var route = parsed?.ToSpaRoute();
        if (parsed is null || route is null)
        {
            LogRefused(_logger);
            return false;
        }
        if (_webHost is null)
        {
            LogNoWebHost(_logger);
            return false;
        }
        LogAccepted(_logger, parsed is DeepLink.Pair ? "pair" : "open");
        lock (_lock)
        {
            _pending = route;
        }
        if (_webHost.PageState == WebPageState.Loaded)
        {
            _ = DeliverAsync();
        }
        return true;
    }

    private async Task DeliverAsync()
    {
        string? route;
        lock (_lock)
        {
            route = _pending;
            _pending = null;
        }
        if (route is null || _webHost is null)
        {
            return;
        }
        try
        {
            await _webHost.SendToJsAsync(NativeHostScript.DeepLinkMessage(route), CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Fire and forget from a platform callback: log, never throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogDeliveryFailed(_logger, e.GetType().FullName);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a deep link that is not otomo://open with a route of the app or a pairing link")]
    private static partial void LogRefused(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Opening a deep link ({Kind})")]
    private static partial void LogAccepted(ILogger logger, string kind);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A deep link was dropped: this app has no web host")]
    private static partial void LogNoWebHost(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A deep link could not be sent to the page ({ExceptionType})")]
    private static partial void LogDeliveryFailed(ILogger logger, string? exceptionType);
}
