using System.Text;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;

namespace Otomo.App.Shared.WebHost;

/// <summary>
/// The web host on MAUI's <see cref="HybridWebView"/>, which D37 expects on Windows (WebView2), Android and iOS
/// (spec 21 §5.2). It uses only the portable <c>Microsoft.Maui.Controls</c> API, so it lives here; it has run on the
/// Android emulator (spec 21 §9.1), not yet on Windows or iOS, and the GTK4 backend has no <c>HybridWebView</c>.
/// </summary>
/// <remarks>
/// <para>
/// The control serves the bundled SPA from <c>wwwroot</c> itself. This host answers the requests for <c>index.html</c>
/// (and extension-less SPA routes), and in debug builds for the bridge contract page (D39), through <see cref="HybridWebView.WebResourceRequested"/> with a copy that loads
/// MAUI's <c>/_framework/hybridwebview.js</c> and the <see cref="NativeHostScript"/> first, and sends the CSP of D38
/// with it. JS → .NET calls go through <c>window.HybridWebView.InvokeDotNet('Invoke', [request])</c> to
/// <see cref="NativeBridgeDispatcher"/>; raw messages (<c>HybridWebView.SendRawMessage</c>) are the
/// <see cref="MessageFromJs"/> fallback. Paths under <c>/_frame/</c> are the frame route of <see cref="NativeFrames"/> (D73).
/// </para>
/// <para>
/// Not covered yet: the navigation rule of spec 21 §8, which needs each platform's web view (the control has no
/// portable navigation event), and the <see cref="WebHostSource.Server"/> fallback, which D37 does not expect on these
/// platforms.
/// </para>
/// </remarks>
public sealed partial class HybridWebViewHost : IOtomoWebHost
{
    private const string Root = "wwwroot";

    private readonly HybridWebView _view;
    private readonly INativePlatform _platform;
    private readonly ActiveConnection _connection;
    private readonly ILogger<HybridWebViewHost> _logger;
    private readonly string _bridgeKey;
    private readonly Dictionary<string, Task<string?>> _documents;
    private readonly NativeFrames _frames;
    private int _served;

    public HybridWebViewHost(INativePlatform platform, NativeBridgeDispatcher dispatcher, ActiveConnection connection, NativeFrames frames,
        ILogger<HybridWebViewHost> logger)
    {
        _frames = frames;
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(dispatcher);
        _platform = platform;
        _connection = connection;
        _logger = logger;
        _bridgeKey = dispatcher.Key;
        // Read before the control asks for them: the response's headers (CSP) must be known when the request arrives.
        _documents = Documents.ToDictionary(path => path, path => Task.Run(() => ReadDocumentAsync(path)), StringComparer.Ordinal);
        _view = new HybridWebView { HybridRoot = Root, DefaultFile = BundledSpaFiles.IndexFile };
        _view.SetInvokeJavaScriptTarget(new InvokeTarget(dispatcher, PageCalled), NativeBridgeJsonContext.Default);
        _view.WebResourceRequested += OnWebResourceRequested;
        _view.RawMessageReceived += (_, e) =>
        {
            if (e.Message is { } message)
            {
                MessageFromJs?.Invoke(this, message);
            }
        };
    }

    /// <summary>The origin <see cref="HybridWebView"/> serves its root from: <c>app://0.0.0.1</c> on Apple platforms, <c>https://0.0.0.1</c> elsewhere.</summary>
    public static string BundledOrigin => OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst() ? "app://0.0.0.1" : "https://0.0.0.1";

    public View View => _view;

    public event EventHandler<string>? MessageFromJs;

    /// <summary>
    /// The control loads the page by itself, and has no portable "loaded" event: the page counts as loaded once its
    /// injected script has made its first bridge call (the SPA asks <c>getConnection</c> when it starts). Not run on any
    /// platform yet (spec 21 §9.1, NA-08).
    /// </summary>
    public WebPageState PageState { get; private set; } = WebPageState.Loading;

    public event EventHandler<WebPageState>? PageStateChanged;

    private void PageCalled() => SetPageState(WebPageState.Loaded);

    private void SetPageState(WebPageState state)
    {
        if (PageState != state)
        {
            PageState = state;
            PageStateChanged?.Invoke(this, state);
        }
    }

    /// <summary>
    /// The control loads the bundled SPA by itself once it is shown. A later load (another profile became active, D41)
    /// sends the page to the root, so <c>index.html</c> is served again with the new connection's CSP (D38) and the SPA
    /// starts with the new connection; the first run on Android found that without it the page stayed where it was. A
    /// server URL is not supported here.
    /// </summary>
    public Task LoadAsync(WebHostSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        ct.ThrowIfCancellationRequested();
        if (source is not WebHostSource.Bundled)
        {
            throw new NotSupportedException("HybridWebViewHost loads only the bundled SPA (D37).");
        }
        if (Volatile.Read(ref _served) == 0)
        {
            return Task.CompletedTask; // The control has not asked for the page yet: it gets the current connection then.
        }
        SetPageState(WebPageState.Loading);
        return _view.Dispatcher.DispatchAsync(() => _view.EvaluateJavaScriptAsync("location.replace('/')"));
    }

    public Task SendToJsAsync(string json, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(json);
        ct.ThrowIfCancellationRequested();
        return _view.Dispatcher.DispatchAsync(() => _view.EvaluateJavaScriptAsync(NativeHostScript.ReceiveCall(json)));
    }

    private void OnWebResourceRequested(object? sender, WebViewWebResourceRequestedEventArgs e)
    {
        if (!string.Equals(WebOrigin.OfNavigation(e.Uri.AbsoluteUri), BundledOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (NativeFrames.IsFrameRequest(e.Uri.AbsoluteUri, BundledOrigin))
        {
            ServeFrame(e);
            return;
        }
        var path = e.Uri.AbsolutePath.TrimStart('/');
        if (path.Length == 0 || !Path.HasExtension(path))
        {
            path = BundledSpaFiles.IndexFile;
        }
        if (!_documents.TryGetValue(path, out var document))
        {
            return; // The control serves the bundle's other files.
        }
        string? html;
        try
        {
            // Normally done long before: the control asks for the page after it is shown.
            html = document.GetAwaiter().GetResult();
        }
#pragma warning disable CA1031 // Leave the request to the control; the page then starts without the bridge, which the log says.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogIndexFailed(_logger, ex);
            return;
        }
        if (html is null)
        {
            return; // Not in this bundle (the contract page of a debug build).
        }
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = HtmlContentType,
            ["Content-Security-Policy"] = BundledSpaContentSecurityPolicy.Build(html, _connection.ServerOrigin),
        };
        e.Handled = true;
        e.SetResponse(200, "OK", headers, new MemoryStream(Encoding.UTF8.GetBytes(html)));
        Volatile.Write(ref _served, 1);
    }

    /// <summary>
    /// The frame route (D73). The control needs the status and headers at once, so the answer is <c>200</c> with the
    /// type its path implies (a block frame is HTML) and <see cref="NativeFrames.SandboxPolicy"/>; the body follows when
    /// fetched, or is a short text when the server refused it.
    /// </summary>
    private void ServeFrame(WebViewWebResourceRequestedEventArgs e)
    {
        e.Handled = true;
        if (NativeFrames.ServerPath(e.Uri.AbsoluteUri, BundledOrigin) is not { } path)
        {
            e.SetResponse(404, "Not Found");
            return;
        }
        var type = path.EndsWith("/frame", StringComparison.Ordinal) ? ".html" : Path.GetExtension(path).ToLowerInvariant();
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = type is ".html" or ".htm" ? HtmlContentType : BundledSpaFiles.ContentTypeOf("x" + type),
            ["Content-Security-Policy"] = NativeFrames.SandboxPolicy,
            ["X-Content-Type-Options"] = "nosniff",
        };
        e.SetResponse(200, "OK", headers, FrameBodyAsync(path));
    }

    private async Task<Stream?> FrameBodyAsync(string path)
    {
        var answer = await _frames.FetchAsync(path, CancellationToken.None).ConfigureAwait(false);
        return new MemoryStream(answer.Body);
    }

    /// <summary>
    /// The <c>Content-Type</c> of the documents this host serves. On Android, MAUI hands the header's value to
    /// <c>WebResourceResponse</c> as the MIME type, gives the encoding (UTF-8) itself and keeps the header too: with a
    /// <c>charset</c> parameter Chromium got the MIME type <c>text/html; charset=utf-8</c> and a doubled header, and showed
    /// the page as text (first run on Android, spec 21 §9.1). So Android gets the bare MIME type; the other platforms
    /// keep the charset in the header until they have run.
    /// </summary>
    internal static string HtmlContentType => OperatingSystem.IsAndroid() ? "text/html" : "text/html; charset=utf-8";

    /// <summary>
    /// The HTML documents of the bundle that get the native bridge and the CSP (D38, D39): the SPA's <c>index.html</c>
    /// and, in debug builds, the bridge contract page.
    /// </summary>
    private static readonly string[] Documents =
    [
        BundledSpaFiles.IndexFile,
#if DEBUG
        "_dev/bridge-contract/index.html",
#endif
    ];

    private async Task<string?> ReadDocumentAsync(string path)
    {
        Stream stream;
        try
        {
            stream = await FileSystem.OpenAppPackageFileAsync($"{Root}/{path}").ConfigureAwait(false);
        }
        catch (FileNotFoundException) when (path != BundledSpaFiles.IndexFile)
        {
            return null;
        }
        await using var _ = stream.ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var html = await reader.ReadToEndAsync().ConfigureAwait(false);
        var script = NativeHostScript.Build(_platform.Name, OtomoAppVersion.Informational, [BundledOrigin],
            "(request) => window.HybridWebView.InvokeDotNet('Invoke', [request])", _bridgeKey);
        return NativeHostScript.InsertIntoHead(html, $"<script src=\"/_framework/hybridwebview.js\"></script><script>{script}</script>");
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The bundled index.html could not be read; the page starts without the native bridge")]
    private static partial void LogIndexFailed(ILogger logger, Exception exception);

    /// <summary>What <c>InvokeDotNet</c> calls: one method that takes the bridge request and returns the reply.</summary>
    public sealed class InvokeTarget(NativeBridgeDispatcher dispatcher, Action called)
    {
        public Task<string> Invoke(string request)
        {
            called();
            return dispatcher.DispatchAsync(request, CancellationToken.None);
        }
    }
}
