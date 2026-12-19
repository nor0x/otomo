using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Otomo.Core;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Fake;

/// <summary>
/// An in-memory <see cref="ISandboxBrowser"/> (spec 10): scripted pages (URL → title and snapshot), tabs, a recorded call
/// log, a tiny PNG for screenshots and a screen stream that sends two alternating JPEG frames and records the input it
/// receives. Errors use the browser service's codes. Unknown URLs get a small generated page, so the Playwright suite can
/// browse anywhere.
/// </summary>
public sealed class FakeSandboxBrowser : ISandboxBrowser
{
    /// <summary>An 8×8 white PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAACXBIWXMAAAABAAAAAQBPJcTWAAAAFUlEQVR4nGP8+/cvAzbAglV00EoAAFeoAxVtG08oAAAAAElFTkSuQmCC");

    /// <summary>Two 64×40 JPEG frames (blue, green) for the fake screen stream.</summary>
    public static readonly byte[][] Frames =
    [
        Convert.FromBase64String("/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYzLjI0LjEwMAD/2wBDAAgQEBMQExYWFhYWFhoYGhsbGxoaGhobGxsdHR0iIiIdHR0bGx0dICAiIiUmJSMjIiMmJigoKDAwLi44ODpFRVP/xABNAAEBAAAAAAAAAAAAAAAAAAAAAwEBAQEAAAAAAAAAAAAAAAAAAAYHEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAKABAAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AiA0VJAAAAAAAAAAAAAAAAAAAAAAP/9k="),
        Convert.FromBase64String("/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYzLjI0LjEwMAD/2wBDAAgQEBMQExYWFhYWFhoYGhsbGxoaGhobGxsdHR0iIiIdHR0bGx0dICAiIiUmJSMjIiMmJigoKDAwLi44ODpFRVP/xABNAAEBAAAAAAAAAAAAAAAAAAAABAEBAQEAAAAAAAAAAAAAAAAAAAUHEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgAKABAAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AoAR2bAAAAAAAAAAAAAAAAAAAAAAP/9k="),
    ];

    private readonly object _gate = new();
    private readonly List<FakeTab> _tabs = [];
    private readonly ConcurrentDictionary<string, FakePage> _pages = new(StringComparer.Ordinal);
    private int _nextTab = 1;

    /// <summary>A page the fake browser serves for <paramref name="Url"/>.</summary>
    public sealed record FakePage(string Url, string Title, string Snapshot);

    private sealed class FakeTab(string id)
    {
        public string Id { get; } = id;
        public FakePage Page { get; set; } = new("about:blank", "", "");
    }

    /// <summary>Every call as <c>op</c> plus its request, in order (e.g. <c>("navigate", request)</c>).</summary>
    public ConcurrentQueue<(string Op, object? Request)> Calls { get; } = new();

    /// <summary>Input frames the screen stream received, in order.</summary>
    public ConcurrentQueue<ScreenInput> ScreenInputs { get; } = new();

    /// <summary>Screen streams that are open.</summary>
    public int OpenScreens => _openScreens;

    private int _openScreens;

    /// <summary>Time between screen frames.</summary>
    public TimeSpan FrameInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    public bool Running { get; private set; }

    public string? Mode { get; private set; }

    /// <summary>Thrown by every call when set.</summary>
    public OtomoException? Failure { get; set; }

    /// <summary>False plays an image without the <c>browser</c> capability: every call fails with <c>browser_unavailable</c>.</summary>
    public bool Available { get; set; } = true;

    /// <summary>Answers act requests; null means <c>{ ok: true }</c> on the current page.</summary>
    public Func<BrowserActRequest, BrowserActResult?>? ActHandler { get; set; }

    /// <summary>Answers evaluate requests; null returns <c>"null"</c>.</summary>
    public Func<BrowserEvaluateRequest, BrowserEvaluateResult>? EvaluateHandler { get; set; }

    /// <summary>Answers download requests; null saves <c>downloads/file.bin</c> of 3 bytes.</summary>
    public Func<BrowserDownloadRequest, BrowserDownloadResult>? DownloadHandler { get; set; }

    /// <summary>Waited on by every call before it answers (e.g. to hold a call while a test takes over the browser).</summary>
    public Func<string, CancellationToken, Task>? Delay { get; set; }

    /// <summary>Serves <paramref name="snapshot"/> for <paramref name="url"/>.</summary>
    public FakeSandboxBrowser AddPage(string url, string title, string snapshot)
    {
        _pages[url] = new FakePage(url, title, snapshot);
        return this;
    }

    /// <summary>The page shown in the active tab.</summary>
    public FakePage? CurrentPage
    {
        get
        {
            lock (_gate)
            {
                return ActiveTab()?.Page;
            }
        }
    }

    private string? _activeId;

    private FakeTab? ActiveTab() => _tabs.FirstOrDefault(t => t.Id == _activeId) ?? _tabs.LastOrDefault();

    private async Task EnterAsync(string op, object? request, CancellationToken ct)
    {
        Calls.Enqueue((op, request));
        if (!Available)
        {
            throw new OtomoException("browser_unavailable", "This sandbox's image has no browser. Use a template based on the full image.", 409);
        }
        if (Failure is { } failure)
        {
            throw failure;
        }
        if (Delay is { } delay)
        {
            await delay(op, ct);
        }
    }

    private void RequireRunning()
    {
        if (!Running)
        {
            throw new OtomoException("browser_not_running", "The browser is not running. Start it first.", 409);
        }
    }

    private FakeTab Tab(string? tabId)
    {
        RequireRunning();
        if (tabId is null)
        {
            return ActiveTab() ?? throw new OtomoException("no_tab", "The browser has no open tab.", 409);
        }
        return _tabs.FirstOrDefault(t => t.Id == tabId) ?? throw new OtomoException("tab_not_found", $"There is no tab '{tabId}'.", 404);
    }

    private BrowserTab[] TabList() => [.. _tabs.Select(t => new BrowserTab(t.Id, t.Page.Url, t.Page.Title, t == ActiveTab()))];

    private FakePage PageFor(string url)
    {
        if (_pages.TryGetValue(url, out var page))
        {
            return page;
        }
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
        return new FakePage(url, host, $"- generic [ref=e1]:\n  - heading \"{host}\" [level=1] [ref=e2]\n  - link \"More\" [ref=e3]");
    }

    public async Task<BrowserStartResult> StartAsync(string mode, CancellationToken ct)
    {
        await EnterAsync("start", mode, ct);
        if (mode is not (BrowserModes.Headless or BrowserModes.Headful))
        {
            throw new OtomoException("invalid_mode", "mode must be 'headless' or 'headful'.", 400);
        }
        lock (_gate)
        {
            if (Running && Mode == mode)
            {
                return new BrowserStartResult("running");
            }
            Running = true;
            Mode = mode;
            if (_tabs.Count == 0)
            {
                var tab = new FakeTab($"t{_nextTab++}");
                _tabs.Add(tab);
                _activeId = tab.Id;
            }
            return new BrowserStartResult("started");
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await EnterAsync("stop", null, ct);
        lock (_gate)
        {
            Running = false;
            Mode = null;
            _tabs.Clear();
            _activeId = null;
        }
    }

    public async Task<BrowserState> StateAsync(CancellationToken ct)
    {
        await EnterAsync("state", null, ct);
        lock (_gate)
        {
            return Running ? new BrowserState(true, Mode, TabList()) : new BrowserState(false, null, []);
        }
    }

    public async Task<BrowserNavigateResult> NavigateAsync(BrowserNavigateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnterAsync("navigate", request, ct);
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "file" or "about"))
        {
            throw new OtomoException("invalid_url", "The URL is not valid. Use an absolute http(s) URL.", 400);
        }
        lock (_gate)
        {
            var tab = Tab(request.TabId);
            tab.Page = PageFor(request.Url);
            _activeId = tab.Id;
            return new BrowserNavigateResult(tab.Page.Url, tab.Page.Title, 200);
        }
    }

    public async Task<BrowserSnapshotResult> SnapshotAsync(BrowserSnapshotRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnterAsync("snapshot", request, ct);
        lock (_gate)
        {
            var tab = Tab(request.TabId);
            var max = request.MaxChars ?? BrowserApi.DefaultSnapshotChars;
            var text = tab.Page.Snapshot;
            var truncated = text.Length > max;
            if (truncated)
            {
                text = text[..max] + $"\n[truncated: {tab.Page.Snapshot.Length - max} more characters]";
            }
            return new BrowserSnapshotResult(tab.Page.Url, tab.Page.Title, tab.Id, text, truncated);
        }
    }

    public async Task<BrowserActResult> ActAsync(BrowserActRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnterAsync("act", request, ct);
        lock (_gate)
        {
            var tab = Tab(request.TabId);
            return ActHandler?.Invoke(request) ?? new BrowserActResult(true, null, tab.Page.Url, tab.Id);
        }
    }

    public async Task<byte[]> ScreenshotAsync(BrowserScreenshotRequest request, CancellationToken ct)
    {
        await EnterAsync("screenshot", request, ct);
        lock (_gate)
        {
            Tab(request?.TabId);
            return Png;
        }
    }

    public async Task<BrowserTabsResult> TabsAsync(BrowserTabsRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnterAsync("tabs", request, ct);
        lock (_gate)
        {
            RequireRunning();
            switch (request.Op)
            {
                case "new":
                    var tab = new FakeTab($"t{_nextTab++}");
                    if (request.Url is { } url)
                    {
                        tab.Page = PageFor(url);
                    }
                    _tabs.Add(tab);
                    _activeId = tab.Id;
                    break;
                case "close":
                    _tabs.Remove(Tab(request.TabId));
                    break;
                case "activate":
                    _activeId = Tab(request.TabId ?? throw new OtomoException("invalid_request", "tabId is required.", 400)).Id;
                    break;
                case "list":
                    break;
                default:
                    throw new OtomoException("invalid_request", "op must be 'new', 'close', 'activate' or 'list'.", 400);
            }
            return new BrowserTabsResult(TabList());
        }
    }

    public async Task<BrowserEvaluateResult> EvaluateAsync(BrowserEvaluateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnterAsync("evaluate", request, ct);
        lock (_gate)
        {
            Tab(request.TabId);
        }
        return EvaluateHandler?.Invoke(request) ?? new BrowserEvaluateResult(true, "null", false, null, null);
    }

    public async Task<BrowserDownloadResult> DownloadAsync(BrowserDownloadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await EnterAsync("download", request, ct);
        lock (_gate)
        {
            Tab(request.TabId);
        }
        return DownloadHandler?.Invoke(request) ?? new BrowserDownloadResult($"{SandboxdApi.WorkspacePath}/downloads/file.bin", 3);
    }

    /// <summary>The first frame, while the browser runs headful (the fake's display); else <c>display_not_running</c>.</summary>
    public Task<byte[]> ScreenSnapshotAsync(int maxWidth, CancellationToken ct)
    {
        Calls.Enqueue(("screenSnapshot", maxWidth));
        if (Failure is { } failure)
        {
            throw failure;
        }
        return Running && Mode == BrowserModes.Headful
            ? Task.FromResult(Frames[0])
            : throw new OtomoException("display_not_running", "The display is not running.", 409);
    }

    public async Task<WebSocket> WatchScreenAsync(CancellationToken ct)
    {
        await EnterAsync("watchScreen", null, ct);
        if (!Running || Mode != BrowserModes.Headful)
        {
            throw new OtomoException("display_not_running", "The display is not running.", 409);
        }
        var (client, server) = InMemoryWebSocketPair.Create();
        Interlocked.Increment(ref _openScreens);
        _ = Task.Run(() => ServeScreenAsync(server), CancellationToken.None);
        return client;
    }

    public async Task<WebSocket> ConnectScreenAsync(CancellationToken ct)
    {
        await EnterAsync("screen", null, ct);
        var (client, server) = InMemoryWebSocketPair.Create();
        Interlocked.Increment(ref _openScreens);
        _ = Task.Run(() => ServeScreenAsync(server), CancellationToken.None);
        return client;
    }

    /// <summary>Sends a frame every <see cref="FrameInterval"/> and records input, until the other side closes.</summary>
    private async Task ServeScreenAsync(WebSocket socket)
    {
        using var stop = new CancellationTokenSource();
        var sender = Task.Run(async () =>
        {
            var n = 0;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var jpeg = Frames[n++ % Frames.Length];
                    var frame = new byte[jpeg.Length + 1];
                    frame[0] = BrowserApi.JpegFrame;
                    jpeg.CopyTo(frame, 1);
                    await socket.SendAsync(frame, WebSocketMessageType.Binary, true, stop.Token);
                    await Task.Delay(FrameInterval, stop.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException or IOException)
            {
                // Closed.
            }
        });
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), CancellationToken.None);
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    try
                    {
                        if (JsonSerializer.Deserialize(message.ToArray(), SandboxdJsonContext.Default.ScreenInput) is { } input)
                        {
                            ScreenInputs.Enqueue(input);
                        }
                    }
                    catch (JsonException)
                    {
                        // sandboxd ignores frames it cannot read.
                    }
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException)
        {
            // Closed.
        }
        finally
        {
            await stop.CancelAsync();
            await sender;
            Interlocked.Decrement(ref _openScreens);
            socket.Dispose();
        }
    }
}
