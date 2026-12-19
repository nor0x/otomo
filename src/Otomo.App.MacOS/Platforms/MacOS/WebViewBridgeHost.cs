using Foundation;
using Microsoft.Extensions.Logging;
using Otomo.App.Shared;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.WebHost;
using WebKit;

namespace Otomo.App.MacOS;

/// <summary>
/// The macOS web host (D37, spec 21 §5.2, §9.1): a <see cref="WKWebView"/> that this host configures itself, shown through
/// <see cref="BridgeWebView"/> and its handler. The counterpart of the Linux head's WebKitGTK host.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The bundled SPA (<c>wwwroot</c> in the bundle's <c>Resources</c>, where <c>MauiAsset</c> files go) is served by a
/// <see cref="IWKUrlSchemeHandler"/> for the scheme <c>app</c>, so the page origin is <c>app://0.0.0.1</c>.
/// <see cref="BundledSpaFiles"/> refuses other hosts and paths outside the folder; HTML documents get the CSP of D38.
/// Paths under <c>/_frame/</c> are the frame route of <see cref="NativeFrames"/> (D73).</item>
/// <item>JS → .NET: the script-message handler <c>otomo</c> with reply (<see cref="IWKScriptMessageHandlerWithReply"/>,
/// <c>postMessage</c> returns a Promise) to <see cref="NativeBridgeDispatcher"/>, for the top frame only. .NET → JS:
/// <c>evaluateJavaScript</c>.</item>
/// <item>One user script (<see cref="NativeHostScript"/>) at document start in the top frame; the script itself checks the
/// origin, since WebKit's user scripts have no allow list on macOS.</item>
/// <item>The navigation delegate applies <see cref="WebNavigationPolicy"/>; other pages go to <see cref="IExternalLauncher"/>.</item>
/// </list>
/// </remarks>
internal sealed partial class WebViewBridgeHost : IOtomoWebHost
{
    public const string Scheme = "app";
    public const string BundledOrigin = "app://0.0.0.1";
    private const string MessageHandlerName = "otomo";

    private readonly BridgeWebView _control;
    private readonly TaskCompletionSource<WKWebView> _platformView = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly INativePlatform _platform;
    private readonly NativeBridgeDispatcher _dispatcher;
    private readonly ActiveConnection _connection;
    private readonly IExternalLauncher _launcher;
    private readonly ILogger<WebViewBridgeHost> _logger;
    private readonly BundledSpaFiles _files;
    private readonly WebNavigationPolicy _navigation;
    private readonly NativeFrames _frames;
    // Frame tasks WebKit stopped before their answer came: they must not be answered (WebKit throws).
    private readonly HashSet<IWKUrlSchemeTask> _stopped = new(ReferenceEqualityComparer.Instance);
    private volatile WebHostSource? _source;

    public WebViewBridgeHost(INativePlatform platform, NativeBridgeDispatcher dispatcher, ActiveConnection connection,
        IExternalLauncher launcher, NativeFrames frames, ILogger<WebViewBridgeHost> logger)
    {
        _frames = frames;
        _platform = platform;
        _dispatcher = dispatcher;
        _connection = connection;
        _launcher = launcher;
        _logger = logger;
        _files = new BundledSpaFiles(Path.Combine(NSBundle.MainBundle.ResourcePath ?? AppContext.BaseDirectory, "wwwroot"), BundledOrigin);
        // With the SPA from a server (the fallback), that server is the active one; otherwise the active connection's.
        _navigation = new WebNavigationPolicy(BundledOrigin,
            () => _source is WebHostSource.Server server ? server.Origin : _connection.ServerOrigin);
        _control = new BridgeWebView(CreateWebView);
    }

    public View View => _control;

    public WebPageState PageState { get; private set; }

    public event EventHandler<WebPageState>? PageStateChanged;

    /// <summary>Never raised: the script-message handler replies, so every call goes through the dispatcher.</summary>
    public event EventHandler<string>? MessageFromJs
    {
        add { }
        remove { }
    }

    public async Task LoadAsync(WebHostSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        var view = await _platformView.Task.WaitAsync(ct);
        await _control.Dispatcher.DispatchAsync(() =>
        {
            _source = source;
            var content = view.Configuration.UserContentController;
            content.RemoveAllUserScripts();
            content.AddUserScript(new WKUserScript(
                new NSString(NativeHostScript.Build(_platform.Name, OtomoAppVersion.Informational, _navigation.AllowedOrigins(),
                    NativeHostScript.WebKitReplyTransport, _dispatcher.Key)),
                WKUserScriptInjectionTime.AtDocumentStart,
                true));
            var start = source is WebHostSource.Server server ? server.Origin + "/" : BundledOrigin + "/";
            LogLoading(_logger, start);
            view.LoadRequest(new NSUrlRequest(new NSUrl(start)));
        });
    }

    public async Task SendToJsAsync(string json, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(json);
        var view = await _platformView.Task.WaitAsync(ct);
        await _control.Dispatcher.DispatchAsync(async () =>
        {
            try
            {
                await view.EvaluateJavaScriptAsync(NativeHostScript.ReceiveCall(json));
            }
            catch (NSErrorException e)
            {
                // A page without the receiver (or a failed load) just misses the message, as on the other platforms.
                LogSendFailed(_logger, e.Error.Code);
            }
        });
    }

    /// <summary>Called by the handler on the UI thread: scheme handler, message handler and delegates exist before the view.</summary>
    private WKWebView CreateWebView()
    {
        var configuration = new WKWebViewConfiguration();
        configuration.SetUrlSchemeHandler(new SchemeHandler(this), Scheme);
        configuration.UserContentController.AddScriptMessageHandler(new MessageHandler(this), WKContentWorld.Page, MessageHandlerName);
        var view = new WKWebView(CoreGraphics.CGRect.Empty, configuration)
        {
            NavigationDelegate = new NavigationDelegate(this),
        };
#if DEBUG
        // Safari's Web Inspector (Develop menu), for debug builds only (docs/guides/native-testing.md).
        view.Inspectable = true;
#endif
        _platformView.TrySetResult(view);
        return view;
    }

    private void SetPageState(WebPageState state)
    {
        if (state != PageState)
        {
            PageState = state;
            PageStateChanged?.Invoke(this, state);
        }
    }

    private void Serve(IWKUrlSchemeTask task)
    {
        var url = task.Request.Url;
        // Frames from the active server (D73), answered once fetched.
        if (NativeFrames.IsFrameRequest(url.AbsoluteString ?? "", BundledOrigin))
        {
            _ = ServeFrameAsync(task, url);
            return;
        }
        try
        {
            if (_files.Resolve(url.AbsoluteString ?? "") is not { } file)
            {
                Finish(task, url, 404, "text/plain; charset=utf-8", [], csp: null);
                return;
            }
            var bytes = File.ReadAllBytes(file.FilePath);
            // Every HTML document gets the policy, computed from its own inline scripts (D38, D39).
            var csp = file.IsDocument
                ? BundledSpaContentSecurityPolicy.Build(System.Text.Encoding.UTF8.GetString(bytes), _connection.ServerOrigin)
                : null;
            Finish(task, url, 200, file.ContentType, bytes, csp);
        }
#pragma warning disable CA1031 // WebKit waits for every task to finish; report a failure instead of throwing into AppKit.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogServeFailed(_logger, e);
            // NSFileReadUnknownError.
            task.DidFailWithError(new NSError(NSError.CocoaErrorDomain, 256));
        }
    }

    private async Task ServeFrameAsync(IWKUrlSchemeTask task, NSUrl url)
    {
        NativeFrameResponse answer;
        try
        {
            answer = NativeFrames.ServerPath(url.AbsoluteString ?? "", BundledOrigin) is { } path
                ? await _frames.FetchAsync(path, CancellationToken.None).ConfigureAwait(false)
                : NativeFrames.Failure(404, "Not Found");
        }
#pragma warning disable CA1031 // WebKit waits for every task to finish; answer instead of losing the task.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogServeFailed(_logger, e);
            answer = NativeFrames.Failure(502, "The frame could not be loaded.");
        }
        // WebKit's objects belong to the main thread, where stopUrlSchemeTask runs too.
        _control.Dispatcher.Dispatch(() =>
        {
            if (!_stopped.Remove(task))
            {
                Finish(task, url, answer.Status, answer.ContentType, answer.Body, answer.ContentSecurityPolicy);
            }
        });
    }

    private void Stop(IWKUrlSchemeTask task)
    {
        if (NativeFrames.IsFrameRequest(task.Request.Url.AbsoluteString ?? "", BundledOrigin))
        {
            _stopped.Add(task);
        }
    }

    private static void Finish(IWKUrlSchemeTask task, NSUrl url, int status, string contentType, byte[] body, string? csp)
    {
        var keys = new List<NSObject> { new NSString("Content-Type"), new NSString("Content-Length") };
        var values = new List<NSObject> { new NSString(contentType), new NSString(body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        if (csp is not null)
        {
            keys.Add(new NSString("Content-Security-Policy"));
            values.Add(new NSString(csp));
            keys.Add(new NSString("X-Content-Type-Options"));
            values.Add(new NSString("nosniff"));
        }
        using var headers = NSDictionary.FromObjectsAndKeys(values.ToArray(), keys.ToArray());
        using var response = new NSHttpUrlResponse(url, status, "HTTP/1.1", headers);
        task.DidReceiveResponse(response);
        if (body.Length > 0)
        {
            using var data = NSData.FromArray(body);
            task.DidReceiveData(data);
        }
        task.DidFinish();
    }

    private void Receive(WKScriptMessage message, Action<NSObject, NSString> reply)
    {
        // Only the top frame of an allowed page talks to the bridge (its script holds the bridge key; D16).
        var frameUrl = message.FrameInfo.Request?.Url?.AbsoluteString;
        var allowed = message.FrameInfo.MainFrame && _navigation.IsAllowedOrigin(frameUrl is null ? null : WebOrigin.OfNavigation(frameUrl));
        // A request is a JSON string; anything else gets the dispatcher's bad_request answer.
        var request = allowed && message.Body is NSString body ? body.ToString() : "";
        _ = ReplyAsync(request, reply);
    }

    private async Task ReplyAsync(string request, Action<NSObject, NSString> reply)
    {
        // The dispatcher never throws; calls run until they finish (the app has no shorter lifetime to cancel them with).
        var answer = await _dispatcher.DispatchAsync(request, CancellationToken.None).ConfigureAwait(false);
        _control.Dispatcher.Dispatch(() => reply(new NSString(answer), null!));
    }

    private bool Decide(WKNavigationAction action)
    {
        var url = action.Request.Url?.AbsoluteString ?? "";
        // A link the user clicked; WebKit has no public user-gesture flag for other navigations, which then stay in the app.
        var userGesture = action.NavigationType == WKNavigationType.LinkActivated;
        var decision = _navigation.Decide(url, action.TargetFrame is null, userGesture);
        if (decision == NavigationDecision.Allow)
        {
            return true;
        }
        var target = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed : null;
        LogKeptInApp(_logger, decision, target?.Scheme ?? "?", target?.IsAbsoluteUri == true ? target.Host : "");
        if (decision == NavigationDecision.OpenExternal && target is not null)
        {
            _ = OpenExternalAsync(target);
        }
        return false;
    }

    private async Task OpenExternalAsync(Uri url)
    {
        try
        {
            await _launcher.OpenAsync(url, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Fire and forget from a WebKit delegate: log, never throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogOpenExternalFailed(_logger, e);
        }
    }

    private sealed class SchemeHandler(WebViewBridgeHost host) : NSObject, IWKUrlSchemeHandler
    {
        [Export("webView:startURLSchemeTask:")]
        public void StartUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask) => host.Serve(urlSchemeTask);

        /// <summary>Bundled files finish inside <see cref="StartUrlSchemeTask"/>; a frame still loading is marked, and not answered.</summary>
        [Export("webView:stopURLSchemeTask:")]
        public void StopUrlSchemeTask(WKWebView webView, IWKUrlSchemeTask urlSchemeTask) => host.Stop(urlSchemeTask);
    }

    private sealed class MessageHandler(WebViewBridgeHost host) : NSObject, IWKScriptMessageHandlerWithReply
    {
        [Export("userContentController:didReceiveScriptMessage:replyHandler:")]
        public void DidReceiveScriptMessage(WKUserContentController userContentController, WKScriptMessage message,
            Action<NSObject, NSString> replyHandler) => host.Receive(message, replyHandler);
    }

    private sealed class NavigationDelegate(WebViewBridgeHost host) : WKNavigationDelegate
    {
        public override void DecidePolicy(WKWebView webView, WKNavigationAction navigationAction, Action<WKNavigationActionPolicy> decisionHandler) =>
            decisionHandler(host.Decide(navigationAction) ? WKNavigationActionPolicy.Allow : WKNavigationActionPolicy.Cancel);

        public override void DidStartProvisionalNavigation(WKWebView webView, WKNavigation navigation) =>
            host.SetPageState(WebPageState.Loading);

        // Deep links wait for the page: its injected receiver exists once the load has finished (DeepLinkRouter). The
        // page takes the keyboard focus of the window, so keys reach it without a click first.
        public override void DidFinishNavigation(WKWebView webView, WKNavigation navigation)
        {
            host.SetPageState(WebPageState.Loaded);
            webView.Window?.MakeFirstResponder(webView);
        }

        // Like WebKitGTK's load-finished, which follows a failed load too: the next load starts again from Loading.
        public override void DidFailProvisionalNavigation(WKWebView webView, WKNavigation navigation, NSError error) =>
            host.SetPageState(WebPageState.Loaded);

        public override void DidFailNavigation(WKWebView webView, WKNavigation navigation, NSError error) =>
            host.SetPageState(WebPageState.Loaded);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Loading {Url}")]
    private static partial void LogLoading(ILogger logger, string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "Navigation kept in the app ({Decision}): {Scheme}://{Host}/…")]
    private static partial void LogKeptInApp(ILogger logger, NavigationDecision decision, string scheme, string host);

    [LoggerMessage(Level = LogLevel.Error, Message = "A bundled file could not be served")]
    private static partial void LogServeFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening a page outside the app failed")]
    private static partial void LogOpenExternalFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "A message to the page was not delivered (WebKit error {Code})")]
    private static partial void LogSendFailed(ILogger logger, nint code);
}
