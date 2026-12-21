using Microsoft.Extensions.Logging;
using Microsoft.Maui.Platforms.Linux.Gtk4.Platform;
using Otomo.App.Shared;
using Otomo.App.Shared.Bridge;
using Otomo.App.Shared.Platform;
using Otomo.App.Shared.Profiles;
using Otomo.App.Shared.WebHost;

namespace Otomo.App.Linux;

/// <summary>
/// The Linux web host (D37, spec 21 §5.2, §9.1): a MAUI <see cref="Microsoft.Maui.Controls.WebView"/> whose GTK4 handler
/// creates a <see cref="WebKit.WebView"/> (WebKitGTK 6.0), which this host sets up as follows.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>The bundled SPA (<c>wwwroot</c> next to the executable) is served from the URI scheme <c>app</c> on host
/// <c>0.0.0.1</c>, registered as secure and CORS-enabled, so the page origin is <c>app://0.0.0.1</c> and a secure context.
/// <see cref="BundledSpaFiles"/> refuses other hosts and paths outside the folder; HTML documents get the CSP of D38.
/// Paths under <c>/_frame/</c> are the frame route of <see cref="NativeFrames"/> (D73).</item>
/// <item>JS → .NET: the script-message handler <c>otomo</c> with reply (<c>postMessage</c> returns a Promise) to
/// <see cref="NativeBridgeDispatcher"/>. .NET → JS: the backend's <c>RunJavaScriptAsync</c>.</item>
/// <item>One user script (<see cref="NativeHostScript"/>) at document start in the top frame, on the allowed origins only.</item>
/// <item><c>decide-policy</c> applies <see cref="WebNavigationPolicy"/>; other pages go to <see cref="IExternalLauncher"/>.</item>
/// <item><c>permission-request</c> grants audio-only user media to the allowed origins (<see cref="MediaCapturePolicy"/>,
/// spec 29 SP-09) and denies every other request. Desktop Linux has no app-level microphone permission; the
/// portal or the sound server applies the system's own.</item>
/// </list>
/// </remarks>
internal sealed partial class WebViewBridgeHost : IOtomoWebHost
{
    public const string Scheme = "app";
    public const string BundledOrigin = "app://0.0.0.1";
    private const string MessageHandler = "otomo";

    // The scheme belongs to the web context, which all web views of the app share; it can be registered only once.
    private static readonly Lock SchemeLock = new();
    private static bool s_schemeRegistered;

    private readonly Microsoft.Maui.Controls.WebView _control = new();
    private readonly TaskCompletionSource<WebKit.WebView> _platformView = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly INativePlatform _platform;
    private readonly NativeBridgeDispatcher _dispatcher;
    private readonly ActiveConnection _connection;
    private readonly IExternalLauncher _launcher;
    private readonly ILogger<WebViewBridgeHost> _logger;
    private readonly BundledSpaFiles _files;
    private readonly WebNavigationPolicy _navigation;
    private readonly NativeFrames _frames;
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
        _files = new BundledSpaFiles(Path.Combine(AppContext.BaseDirectory, "wwwroot"), BundledOrigin);
        // With the SPA from a server (the fallback), that server is the active one; otherwise the active connection's.
        _navigation = new WebNavigationPolicy(BundledOrigin,
            () => _source is WebHostSource.Server server ? server.Origin : _connection.ServerOrigin);
        _control.HandlerChanged += (_, _) =>
        {
            if (_control.Handler?.PlatformView is WebKit.WebView view && !_platformView.Task.IsCompleted)
            {
                Configure(view);
                _platformView.TrySetResult(view);
            }
        };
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
            var origins = _navigation.AllowedOrigins();
            var content = view.GetUserContentManager();
            content.RemoveAllScripts();
            content.AddScript(WebKit.UserScript.New(
                NativeHostScript.Build(_platform.Name, OtomoAppVersion.Informational, origins, NativeHostScript.WebKitReplyTransport, _dispatcher.Key),
                WebKit.UserContentInjectedFrames.TopFrame,
                WebKit.UserScriptInjectionTime.Start,
                AllowList(origins),
                null));
            var start = source is WebHostSource.Server server ? server.Origin + "/" : BundledOrigin + "/";
            LogLoading(_logger, start);
            view.LoadUri(start);
        });
    }

    public async Task SendToJsAsync(string json, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(json);
        var view = await _platformView.Task.WaitAsync(ct);
        await _control.Dispatcher.DispatchAsync(() => view.RunJavaScriptAsync(NativeHostScript.ReceiveCall(json)));
    }

    /// <summary>WebKit's allow-list patterns cannot name a port (D37), so they list scheme and host; the script checks the origin.</summary>
    private static string[] AllowList(IEnumerable<string> origins) =>
        [.. origins.Select(o => new Uri(o)).Select(u => $"{u.Scheme}://{u.Host}/*").Distinct()];

    private void Configure(WebKit.WebView view)
    {
        var context = view.GetContext();
        lock (SchemeLock)
        {
            if (!s_schemeRegistered)
            {
                context.RegisterUriScheme(Scheme, Serve);
                var security = context.GetSecurityManager();
                security.RegisterUriSchemeAsSecure(Scheme);
                security.RegisterUriSchemeAsCorsEnabled(Scheme);
                s_schemeRegistered = true;
            }
        }
#if DEBUG
        // The WebKit inspector (right-click → Inspect Element), for debug builds only (docs/guides/native-testing.md).
        view.GetSettings().SetEnableDeveloperExtras(true);
#endif
        var content = view.GetUserContentManager();
        if (!content.RegisterScriptMessageHandlerWithReply(MessageHandler, null))
        {
            throw new InvalidOperationException("The web view refused the bridge's script-message handler.");
        }
        content.OnScriptMessageWithReplyReceived += OnScriptMessage;
        view.OnDecidePolicy += OnDecidePolicy;
        // Voice input (spec 29): getUserMedia, which WebKitGTK keeps off unless the app turns it on.
        view.GetSettings().SetEnableMediaStream(true);
        view.OnPermissionRequest += OnPermissionRequest;
        // Deep links wait for the page: its injected receiver exists once the load has finished (DeepLinkRouter).
        view.OnLoadChanged += (_, e) =>
        {
            var state = e.LoadEvent switch
            {
                WebKit.LoadEvent.Started => WebPageState.Loading,
                WebKit.LoadEvent.Finished => WebPageState.Loaded,
                _ => PageState,
            };
            if (state != PageState)
            {
                PageState = state;
                PageStateChanged?.Invoke(this, state);
            }
            // The page takes the keyboard focus of the window: without it keys reach nothing until a click, and the page
            // reports document.hasFocus() false even while the window is in front (the SPA notifies only when it is false).
            if (e.LoadEvent == WebKit.LoadEvent.Finished)
            {
                view.GrabFocus();
            }
        };
    }

    private void Serve(WebKit.URISchemeRequest request)
    {
        // Frames from the active server (D73), answered once fetched.
        if (NativeFrames.IsFrameRequest(request.GetUri(), BundledOrigin))
        {
            _ = ServeFrameAsync(request);
            return;
        }
        try
        {
            if (_files.Resolve(request.GetUri()) is not { } file)
            {
                Finish(request, 404, "Not Found", "text/plain; charset=utf-8", [], csp: null);
                return;
            }
            var bytes = File.ReadAllBytes(file.FilePath);
            // Every HTML document gets the policy, computed from its own inline scripts (D38, D39).
            var csp = file.IsDocument
                ? BundledSpaContentSecurityPolicy.Build(System.Text.Encoding.UTF8.GetString(bytes), _connection.ServerOrigin)
                : null;
            Finish(request, 200, "OK", file.ContentType, bytes, csp);
        }
#pragma warning disable CA1031 // WebKit waits for every request to finish; report a failure instead of throwing into GLib.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogServeFailed(_logger, e);
            request.FinishError(GLib.Error.NewLiteral(Gio.Functions.IoErrorQuark(), (int)Gio.IOErrorEnum.Failed, "The file could not be read."));
        }
    }

    private async Task ServeFrameAsync(WebKit.URISchemeRequest request)
    {
        NativeFrameResponse answer;
        try
        {
            answer = NativeFrames.ServerPath(request.GetUri(), BundledOrigin) is { } path
                ? await _frames.FetchAsync(path, CancellationToken.None).ConfigureAwait(false)
                : NativeFrames.Failure(404, "Not Found");
        }
#pragma warning disable CA1031 // WebKit waits for every request to finish; answer instead of losing the task.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogServeFailed(_logger, e);
            answer = NativeFrames.Failure(502, "The frame could not be loaded.");
        }
        // WebKit's objects belong to the main thread.
        _control.Dispatcher.Dispatch(() => Finish(request, (uint)answer.Status, answer.Status < 400 ? "OK" : "Error",
            answer.ContentType, answer.Body, answer.ContentSecurityPolicy));
    }

    private static void Finish(WebKit.URISchemeRequest request, uint status, string reason, string contentType, byte[] body, string? csp)
    {
        // GLib.Bytes.New refuses an empty buffer (GirCore adds its length as memory pressure).
        var stream = body.Length == 0 ? Gio.MemoryInputStream.New() : Gio.MemoryInputStream.NewFromBytes(GLib.Bytes.New(body));
        var response = WebKit.URISchemeResponse.New(stream, body.Length);
        response.SetStatus(status, reason);
        response.SetContentType(contentType);
        if (csp is not null)
        {
            var headers = Soup.MessageHeaders.New(Soup.MessageHeadersType.Response);
            headers.Append("Content-Security-Policy", csp);
            headers.Append("X-Content-Type-Options", "nosniff");
            response.SetHttpHeaders(headers);
        }
        request.FinishWithResponse(response);
    }

    private bool OnScriptMessage(WebKit.UserContentManager sender, WebKit.UserContentManager.ScriptMessageWithReplyReceivedSignalArgs e)
    {
        var value = e.Value;
        var context = value.GetContext();
        var reply = e.Reply;
        // A request is a JSON string; anything else gets the dispatcher's bad_request answer.
        var request = value.IsString() ? value.ToString() : "";
        _ = ReplyAsync(request, context, reply);
        return true;
    }

    private async Task ReplyAsync(string request, JavaScriptCore.Context context, WebKit.ScriptMessageReply reply)
    {
        // The dispatcher never throws; calls run until they finish (the app has no shorter lifetime to cancel them with).
        var answer = await _dispatcher.DispatchAsync(request, CancellationToken.None).ConfigureAwait(false);
        _control.Dispatcher.Dispatch(() => reply.ReturnValue(JavaScriptCore.Value.NewString(context, answer)));
    }

    private bool OnPermissionRequest(WebKit.WebView sender, WebKit.WebView.PermissionRequestSignalArgs e)
    {
        // WebKitGTK does not say which frame asks; untrusted frames are sandboxed and their Permissions-Policy has no
        // microphone, so a request reaching this handler comes from the page itself.
        var allowed = e.Request is WebKit.UserMediaPermissionRequest media
            && MediaCapturePolicy.Allows(_navigation, WebOrigin.OfNavigation(sender.GetUri() ?? ""), media.IsForAudioDevice, media.IsForVideoDevice);
        if (allowed)
        {
            e.Request.Allow();
        }
        else
        {
            e.Request.Deny();
        }
        return true;
    }

    private bool OnDecidePolicy(WebKit.WebView sender, WebKit.WebView.DecidePolicySignalArgs e)
    {
        if (e.DecisionType is not (WebKit.PolicyDecisionType.NavigationAction or WebKit.PolicyDecisionType.NewWindowAction))
        {
            return false;
        }
        var action = ((WebKit.NavigationPolicyDecision)e.Decision).GetNavigationAction();
        var url = action.GetRequest().GetUri();
        var decision = _navigation.Decide(url, e.DecisionType == WebKit.PolicyDecisionType.NewWindowAction, action.IsUserGesture());
        if (decision == NavigationDecision.Allow)
        {
            return false;
        }
        e.Decision.Ignore();
        var target = Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed : null;
        LogKeptInApp(_logger, decision, target?.Scheme ?? "?", target?.IsAbsoluteUri == true ? target.Host : "");
        if (decision == NavigationDecision.OpenExternal && target is not null)
        {
            _ = OpenExternalAsync(target);
        }
        return true;
    }

    private async Task OpenExternalAsync(Uri url)
    {
        try
        {
            await _launcher.OpenAsync(url, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Fire and forget from a GLib signal: log, never throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogOpenExternalFailed(_logger, e);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Loading {Url}")]
    private static partial void LogLoading(ILogger logger, string url);

    [LoggerMessage(Level = LogLevel.Information, Message = "Navigation kept in the app ({Decision}): {Scheme}://{Host}/…")]
    private static partial void LogKeptInApp(ILogger logger, NavigationDecision decision, string scheme, string host);

    [LoggerMessage(Level = LogLevel.Error, Message = "A bundled file could not be served")]
    private static partial void LogServeFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Opening a page outside the app failed")]
    private static partial void LogOpenExternalFailed(ILogger logger, Exception exception);
}
