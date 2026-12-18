using System.Net.Sockets;
using System.Text.Json;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>
/// The sandbox browser (spec 10 §5.1): starts the virtual display (Xvfb on <c>:99</c> with openbox) and the
/// <c>otomo-browser</c> node service on demand, as managed processes (<see cref="ProcessManager"/>), and forwards
/// <c>/v1/browser/*</c> to the service over its Unix socket. The service never listens on TCP and Chromium's DevTools
/// protocol runs over a pipe, so nothing in the container exposes a debugging port. Settings (environment):
/// <c>OTOMO_BROWSER_SERVICE</c> (default <c>/opt/otomo/browser/server.mjs</c>), <c>OTOMO_DISPLAY</c> (<c>:99</c>).
/// </summary>
public sealed class BrowserHost : IDisposable
{
    private const string DefaultService = "/opt/otomo/browser/server.mjs";
    private const string DefaultNodePath = "/usr/local/lib/node_modules";
    private const int MaxRequestBytes = 1024 * 1024;

    private readonly SandboxdOptions _options;
    private readonly ProcessManager _processes;
    private readonly ILogger<BrowserHost> _log;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly HttpClient _http;
    private string? _display;
    private string? _windowManager;
    private string? _service;

    public BrowserHost(SandboxdOptions options, ProcessManager processes, ILogger<BrowserHost> log)
    {
        _options = options;
        _processes = processes;
        _log = log;
        _http = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        })
        { BaseAddress = new Uri("http://otomo-browser/"), Timeout = Timeout.InfiniteTimeSpan };
    }

    public string SocketPath => Path.Combine(_options.StateDir, "browser", "browser.sock");

    /// <summary>The X display, e.g. <c>:99</c>.</summary>
    public string Display => Environment.GetEnvironmentVariable("OTOMO_DISPLAY") is { Length: > 1 } d ? d : ":99";

    private string DisplaySocket => "/tmp/.X11-unix/X" + Display.TrimStart(':');

    private string DisplayLock => $"/tmp/.X{Display.TrimStart(':')}-lock";

    public bool HasBrowser => _options.Capabilities.Contains("browser", StringComparer.Ordinal);

    public bool HasDesktop => _options.Capabilities.Contains("desktop", StringComparer.Ordinal);

    public bool ServiceRunning => IsRunning(_service);

    public bool DisplayRunning => IsRunning(_display) && File.Exists(DisplaySocket);

    private bool IsRunning(string? processId)
    {
        if (processId is null)
        {
            return false;
        }
        try
        {
            return _processes.Get(processId).Status == ProcessStatuses.Running;
        }
        catch (SandboxdException)
        {
            return false;
        }
    }

    public void RequireBrowser()
    {
        if (!HasBrowser)
        {
            throw SandboxdException.Conflict("browser_unavailable", "This sandbox's image has no browser. Use a template based on the full image.");
        }
    }

    // ---- display ------------------------------------------------------------------------------------------------------

    /// <summary>Starts Xvfb and the window manager unless they run.</summary>
    public async Task EnsureDisplayAsync(CancellationToken ct)
    {
        if (!HasDesktop)
        {
            throw SandboxdException.Conflict("display_unavailable", "This sandbox's image has no desktop for a headful browser.");
        }
        await _lock.WaitAsync(ct);
        try
        {
            if (DisplayRunning)
            {
                return;
            }
            Stop(ref _windowManager);
            Stop(ref _display);
            // A container restart keeps /tmp: a lock of an earlier Xvfb would make the new one refuse to start.
            File.Delete(DisplayLock);
            var sockets = Path.GetDirectoryName(DisplaySocket)!;
            if (Directory.Exists(sockets))
            {
                File.Delete(DisplaySocket);
            }
            else if (!OperatingSystem.IsWindows())
            {
                // X clients look for the display's socket here; X expects the folder sticky and writable for all.
                Directory.CreateDirectory(sockets, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
                    | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute
                    | UnixFileMode.StickyBit);
            }
            var size = $"{BrowserApi.ScreenWidth}x{BrowserApi.ScreenHeight}x24";
            _display = _processes.Start(new ProcessStartSpec
            {
                Command = "Xvfb",
                Args = [Display, "-screen", "0", size, "-nolisten", "tcp", "-noreset"],
                Name = "xvfb",
            }).ProcessId;
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (!File.Exists(DisplaySocket))
            {
                if (!IsRunning(_display) || started.Elapsed > TimeSpan.FromSeconds(15))
                {
                    var error = Tail(_display, ProcessStream.Stderr);
                    Stop(ref _display);
                    throw new SandboxdException(500, "display_failed", "The virtual display did not start: " + error);
                }
                await Task.Delay(50, ct);
            }
            try
            {
                _windowManager = _processes.Start(new ProcessStartSpec
                {
                    Command = "openbox",
                    Env = new Dictionary<string, string> { ["DISPLAY"] = Display },
                    Name = "openbox",
                }).ProcessId;
            }
            catch (SandboxdException ex)
            {
                // Chromium works without a window manager; it only cannot be maximized.
                _log.LogWarning("The window manager did not start: {Error}", ex.Message);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    // ---- service ------------------------------------------------------------------------------------------------------

    private async Task EnsureServiceAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (ServiceRunning)
            {
                return;
            }
            Stop(ref _service);
            var script = Environment.GetEnvironmentVariable("OTOMO_BROWSER_SERVICE") is { Length: > 0 } s ? s : DefaultService;
            var env = new Dictionary<string, string>
            {
                ["OTOMO_BROWSER_SOCKET"] = SocketPath,
                ["DISPLAY"] = Display,
                ["NODE_PATH"] = Environment.GetEnvironmentVariable("NODE_PATH") is { Length: > 0 } p ? p : DefaultNodePath,
            };
            _service = _processes.Start(new ProcessStartSpec { Command = "node", Args = [script], Env = env, Name = "otomo-browser" }).ProcessId;
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using var probe = await _http.GetAsync("v1/browser/state", ct);
                    if (probe.IsSuccessStatusCode)
                    {
                        return;
                    }
                }
                catch (HttpRequestException)
                {
                    // Not listening yet.
                }
                if (!IsRunning(_service) || started.Elapsed > TimeSpan.FromSeconds(20))
                {
                    var error = Tail(_service, ProcessStream.Stderr);
                    Stop(ref _service);
                    throw new SandboxdException(500, "browser_start_failed", "The browser service did not start: " + error);
                }
                await Task.Delay(100, ct);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Stops the browser, its service and the display.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (ServiceRunning)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var response = await _http.PostAsync("v1/browser/stop", null, timeout.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // The service is killed below anyway.
            }
        }
        await _lock.WaitAsync(ct);
        try
        {
            string?[] ids = [_service, _windowManager, _display];
            Stop(ref _service);
            Stop(ref _windowManager);
            Stop(ref _display);
            await WaitForExitAsync(ids, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Waits up to 5 seconds for SIGTERMed processes to end, then kills what is left.</summary>
    private async Task WaitForExitAsync(string?[] processIds, CancellationToken ct)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (processIds.Any(IsRunning))
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(5))
            {
                foreach (var id in processIds.Where(IsRunning))
                {
                    try
                    {
                        _processes.Signal(id!, "SIGKILL");
                    }
                    catch (SandboxdException)
                    {
                        // Gone meanwhile.
                    }
                }
                return;
            }
            await Task.Delay(50, ct);
        }
    }

    private void Stop(ref string? processId)
    {
        if (processId is not null && IsRunning(processId))
        {
            try
            {
                _processes.Signal(processId, "SIGTERM");
            }
            catch (SandboxdException)
            {
                // Already gone.
            }
        }
        processId = null;
    }

    private string Tail(string? processId, ProcessStream stream)
    {
        if (processId is null)
        {
            return "(no output)";
        }
        try
        {
            var file = Path.Combine(_options.ProcessDir, processId, stream == ProcessStream.Stdout ? "stdout" : "stderr");
            var text = File.Exists(file) ? File.ReadAllText(file) : "";
            text = text.Trim();
            return text.Length == 0 ? "(no output)" : text.Length > 1000 ? text[^1000..] : text;
        }
        catch (IOException)
        {
            return "(no output)";
        }
    }

    // ---- forwarding ---------------------------------------------------------------------------------------------------

    /// <summary><c>/v1/browser/{rest}</c>: starts what <c>start</c> needs and passes everything else to the running service.</summary>
    public async Task ForwardAsync(HttpContext context, string rest)
    {
        RequireBrowser();
        var ct = context.RequestAborted;
        var method = context.Request.Method;
        if (rest == "stop" && HttpMethods.IsPost(method))
        {
            await StopAsync(ct);
            context.Response.StatusCode = 204;
            return;
        }
        if (rest == "state" && HttpMethods.IsGet(method) && !ServiceRunning)
        {
            await Http.WriteJsonAsync(context, new BrowserState(false, null, []), SandboxdJsonContext.Default.BrowserState);
            return;
        }
        var body = await ReadBodyAsync(context.Request, ct);
        if (rest == "start" && HttpMethods.IsPost(method))
        {
            var start = Parse(body, SandboxdJsonContext.Default.BrowserStartRequest);
            if (start.Mode == BrowserModes.Headful)
            {
                await EnsureDisplayAsync(ct);
            }
            else if (start.Mode != BrowserModes.Headless)
            {
                throw SandboxdException.BadRequest("invalid_mode", "mode must be 'headless' or 'headful'.");
            }
            await EnsureServiceAsync(ct);
        }
        else if (!ServiceRunning)
        {
            throw SandboxdException.Conflict("browser_not_running", "The browser is not running. Start it first.");
        }

        using var request = new HttpRequestMessage(new HttpMethod(method), "v1/browser/" + rest);
        if (body.Length > 0)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new SandboxdException(503, "browser_unavailable", "The browser service does not answer: " + ex.Message);
        }
        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            if (response.Content.Headers.ContentType is { } type)
            {
                context.Response.ContentType = type.ToString();
            }
            if (response.Content.Headers.ContentLength is { } length)
            {
                context.Response.ContentLength = length;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await stream.CopyToAsync(context.Response.Body, ct);
        }
    }

    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxRequestBytes)
            {
                throw new SandboxdException(413, "request_too_large", "The request body is too large.");
            }
        }
        return buffer.ToArray();
    }

    private static T Parse<T>(byte[] body, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        try
        {
            return JsonSerializer.Deserialize(body, type) ?? throw SandboxdException.BadRequest("invalid_request", "The request body is empty.");
        }
        catch (JsonException ex)
        {
            throw SandboxdException.BadRequest("invalid_request", "The request body is not valid JSON: " + ex.Message);
        }
    }

    public void Dispose()
    {
        Stop(ref _service);
        Stop(ref _windowManager);
        Stop(ref _display);
        _http.Dispose();
        _lock.Dispose();
    }
}

internal static class BrowserEndpoints
{
    public static void Map(RouteGroupBuilder v1) =>
        v1.Map("/browser/{**rest}", c => c.Service<BrowserHost>().ForwardAsync(c, c.Request.RouteValues["rest"] as string ?? ""));
}
