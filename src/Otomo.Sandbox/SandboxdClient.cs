using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Otomo.Core;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox;

/// <summary>
/// The sandboxd HTTP client (spec 09 §5.2) for one running sandbox. Errors from sandboxd become
/// <see cref="OtomoException"/>s with sandboxd's error code and status; an unreachable sandboxd becomes
/// <c>sandbox_unavailable</c> (503). The token is sent on every request and never logged.
/// </summary>
public sealed class SandboxdClient : ISandboxSession
{
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    };

    private static readonly HttpClient Http = new(SharedHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly Uri _endpoint;
    private readonly string _token;
    private readonly Action? _onActivity;

    public SandboxdClient(Guid sandboxId, Uri endpoint, string token, Action? onActivity = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        SandboxId = sandboxId;
        _endpoint = endpoint.AbsoluteUri.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + "/");
        _token = token;
        _onActivity = onActivity;
        Browser = new BrowserClient(this);
    }

    public Guid SandboxId { get; }

    public ISandboxBrowser Browser { get; }

    public Uri Endpoint => _endpoint;

    private static SandboxdJsonContext Json => SandboxdJsonContext.Default;

    public Task<HealthInfo> HealthAsync(CancellationToken ct) => GetJsonAsync("v1/health", Json.HealthInfo, ct);

    public Task<ExecResult> ExecAsync(ExecRequest request, CancellationToken ct) => PostJsonAsync("v1/exec", request, Json.ExecRequest, Json.ExecResult, ct);

    public Task<ProcessInfo> StartProcessAsync(ProcessStartSpec spec, CancellationToken ct) =>
        PostJsonAsync("v1/processes", spec, Json.ProcessStartSpec, Json.ProcessInfo, ct);

    public Task<ProcessInfo> GetProcessAsync(string processId, CancellationToken ct) =>
        GetJsonAsync($"v1/processes/{Uri.EscapeDataString(processId)}", Json.ProcessInfo, ct);

    public async Task<IReadOnlyList<ProcessInfo>> ListProcessesAsync(CancellationToken ct) => await GetJsonAsync("v1/processes", Json.ProcessInfoArray, ct);

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadProcessOutputAsync(string processId, ProcessStream stream, long offset, bool follow,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var path = $"v1/processes/{Uri.EscapeDataString(processId)}/output?stream={(stream == ProcessStream.Stdout ? "stdout" : "stderr")}"
            + $"&offset={offset.ToString(CultureInfo.InvariantCulture)}&follow={(follow ? "true" : "false")}";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), HttpCompletionOption.ResponseHeadersRead, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await body.ReadAsync(buffer, ct)) > 0)
        {
            _onActivity?.Invoke();
            yield return buffer.AsMemory(0, read).ToArray();
        }
    }

    public async Task WriteProcessStdinAsync(string processId, Stream input, bool close, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post,
            $"v1/processes/{Uri.EscapeDataString(processId)}/stdin?close={(close ? "true" : "false")}")
        { Content = new StreamContent(input) },
            HttpCompletionOption.ResponseContentRead, ct);
    }

    public async Task SignalProcessAsync(string processId, string signal, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, $"v1/processes/{Uri.EscapeDataString(processId)}/signal")
        {
            Content = JsonContent.Create(new SignalRequest(signal), Json.SignalRequest),
        }, HttpCompletionOption.ResponseContentRead, ct);
    }

    public Task<FileStat> StatAsync(string path, CancellationToken ct) => GetJsonAsync("v1/files/stat?path=" + Q(path), Json.FileStat, ct);

    public async Task<FileListing> ListAsync(string path, int depth, string? glob, CancellationToken ct)
    {
        var url = $"v1/files/list?path={Q(path)}&depth={depth.ToString(CultureInfo.InvariantCulture)}" + (glob is null ? "" : "&glob=" + Q(glob));
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseContentRead, ct);
        var entries = await response.Content.ReadFromJsonAsync(Json.FileStatArray, ct) ?? [];
        var truncated = response.Headers.TryGetValues(SandboxdApi.TruncatedHeader, out var values) && values.FirstOrDefault() == "true";
        return new FileListing(entries, truncated);
    }

    public async Task<FileContent> ReadFileAsync(string path, long offset, long? limit, CancellationToken ct)
    {
        var url = $"v1/files/content?path={Q(path)}&offset={offset.ToString(CultureInfo.InvariantCulture)}"
            + (limit is { } l ? "&limit=" + l.ToString(CultureInfo.InvariantCulture) : "");
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseContentRead, ct);
        var data = await response.Content.ReadAsByteArrayAsync(ct);
        var total = response.Headers.TryGetValues(SandboxdApi.TotalSizeHeader, out var values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : data.Length;
        return new FileContent(data, Math.Min(offset, total), total);
    }

    public async Task WriteFileAsync(string path, Stream content, string? mode, CancellationToken ct)
    {
        var url = "v1/files/content?path=" + Q(path) + (mode is null ? "" : "&mode=" + Q(mode));
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, url) { Content = new StreamContent(content) },
            HttpCompletionOption.ResponseContentRead, ct);
    }

    public Task<EditResult> EditFileAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct) =>
        PostJsonAsync("v1/files/edit", new EditRequest(path, oldText, newText, replaceAll), Json.EditRequest, Json.EditResult, ct);

    public async Task DeleteFileAsync(string path, bool recursive, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, $"v1/files?path={Q(path)}&recursive={(recursive ? "true" : "false")}"),
            HttpCompletionOption.ResponseContentRead, ct);
    }

    public Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct) =>
        PostJsonAsync("v1/files/search", request, Json.SearchRequest, Json.SearchResult, ct);

    public async Task<Stream> DownloadArchiveAsync(string path, CancellationToken ct)
    {
        var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, "v1/files/archive?path=" + Q(path)), HttpCompletionOption.ResponseHeadersRead, ct);
        return new ResponseStream(response, await response.Content.ReadAsStreamAsync(ct));
    }

    public async Task UploadArchiveAsync(string path, Stream tar, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Put, "v1/files/archive?path=" + Q(path)) { Content = new StreamContent(tar) },
            HttpCompletionOption.ResponseContentRead, ct);
    }

    public async Task<IReadOnlyList<ListeningPort>> ListPortsAsync(CancellationToken ct) => await GetJsonAsync("v1/ports", Json.ListeningPortArray, ct);

    public async Task<IReadOnlyList<TerminalSessionInfo>> ListTerminalsAsync(CancellationToken ct) => await GetJsonAsync("v1/pty", Json.TerminalSessionInfoArray, ct);

    public async Task KillTerminalAsync(string session, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, "v1/pty/" + Uri.EscapeDataString(session)),
            HttpCompletionOption.ResponseContentRead, ct);
    }

    public Task<WebSocket> ConnectTerminalAsync(string session, int cols, int rows, string? command, IReadOnlyDictionary<string, string>? envFiles, CancellationToken ct)
    {
        var path = new StringBuilder($"v1/pty/{Uri.EscapeDataString(session)}?cols={cols.ToString(CultureInfo.InvariantCulture)}&rows={rows.ToString(CultureInfo.InvariantCulture)}")
            .Append(command is null ? "" : "&command=" + Q(command));
        foreach (var (name, file) in envFiles ?? new Dictionary<string, string>())
        {
            path.Append("&envFile=").Append(Q(name + ":" + file));
        }
        return ConnectWebSocketAsync(path.ToString(), [], ct);
    }

    public async Task<HttpResponseMessage> ProxyAsync(int port, HttpRequestMessage request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        _onActivity?.Invoke();
        var target = request.RequestUri?.IsAbsoluteUri == true ? request.RequestUri.PathAndQuery : request.RequestUri?.OriginalString ?? "/";
        request.RequestUri = new Uri(_endpoint, $"v1/proxy/{port.ToString(CultureInfo.InvariantCulture)}/{target.TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        try
        {
            return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(ex);
        }
    }

    public Task<WebSocket> ConnectBridgeAsync(CancellationToken ct) => ConnectWebSocketAsync("v1/bridge", [], ct);

    public Task<WebSocket> ConnectProxyWebSocketAsync(int port, string pathAndQuery, IReadOnlyList<string> subProtocols, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pathAndQuery);
        return ConnectWebSocketAsync($"v1/proxy/{port.ToString(CultureInfo.InvariantCulture)}/{pathAndQuery.TrimStart('/')}", subProtocols, ct);
    }

    public async Task<WebSocket> ConnectStdioAsync(StdioSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var path = new StringBuilder("v1/stdio?command=").Append(Q(spec.Command));
        foreach (var arg in spec.Args)
        {
            path.Append("&args=").Append(Q(arg));
        }
        if (spec.Cwd is not null)
        {
            path.Append("&cwd=").Append(Q(spec.Cwd));
        }
        var socket = await ConnectWebSocketAsync(path.ToString(), [], ct);
        try
        {
            var start = JsonSerializer.SerializeToUtf8Bytes(new StdioStart(new Dictionary<string, string>(spec.Env)), Json.StdioStart);
            await socket.SendAsync(start, WebSocketMessageType.Text, endOfMessage: true, ct);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Health checks, the bridge connection and screen snapshots (spec 26 §6.8: the home page is passive) are otomo's own
    /// traffic: they do not keep a sandbox from going idle.
    /// </summary>
    internal static bool IsHousekeeping(string path) =>
        path.StartsWith("v1/health", StringComparison.Ordinal) || path.StartsWith("v1/bridge", StringComparison.Ordinal)
        || path.StartsWith("v1/screen/snapshot", StringComparison.Ordinal) || path.StartsWith("v1/screen?watch=1", StringComparison.Ordinal);

    private async Task<WebSocket> ConnectWebSocketAsync(string path, IReadOnlyList<string> subProtocols, CancellationToken ct)
    {
        if (!IsHousekeeping(path))
        {
            _onActivity?.Invoke();
        }
        var uri = new UriBuilder(new Uri(_endpoint, path)) { Scheme = _endpoint.Scheme == "https" ? "wss" : "ws" }.Uri;
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + _token);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        socket.Options.CollectHttpResponseDetails = true;
        foreach (var protocol in subProtocols)
        {
            socket.Options.AddSubProtocol(protocol);
        }
        try
        {
            await socket.ConnectAsync(uri, ct);
            return socket;
        }
        catch (WebSocketException ex)
        {
            var status = (int)socket.HttpStatusCode;
            socket.Dispose();
            if (status is >= 400 and < 500)
            {
                throw new OtomoException(status == 404 ? "not_found" : "bad_request", "sandboxd refused the connection: " + ex.Message, status);
            }
            throw Unavailable(ex);
        }
    }

    private async Task<T> GetJsonAsync<T>(string path, JsonTypeInfo<T> type, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, path), HttpCompletionOption.ResponseContentRead, ct);
        return await response.Content.ReadFromJsonAsync(type, ct) ?? throw new OtomoException("sandbox_protocol_error", "sandboxd sent an empty response.", 502);
    }

    private async Task<TOut> PostJsonAsync<TIn, TOut>(string path, TIn body, JsonTypeInfo<TIn> input, JsonTypeInfo<TOut> output, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, input) },
            HttpCompletionOption.ResponseContentRead, ct);
        return await response.Content.ReadFromJsonAsync(output, ct) ?? throw new OtomoException("sandbox_protocol_error", "sandboxd sent an empty response.", 502);
    }

    /// <summary>Sends with the token; non-success answers throw <see cref="OtomoException"/> with sandboxd's error.</summary>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> create, HttpCompletionOption completion, CancellationToken ct)
    {
        using var request = create();
        if (!IsHousekeeping(request.RequestUri!.OriginalString))
        {
            _onActivity?.Invoke();
        }
        request.RequestUri = new Uri(_endpoint, request.RequestUri!.OriginalString);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, completion, ct);
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(ex);
        }
        if (response.IsSuccessStatusCode)
        {
            return response;
        }
        using (response)
        {
            SandboxdError? error = null;
            try
            {
                error = await response.Content.ReadFromJsonAsync(Json.SandboxdError, ct);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                // Not a sandboxd error body.
            }
            var status = (int)response.StatusCode;
            if (status == 401)
            {
                throw new OtomoException("sandbox_unavailable", "sandboxd rejected the sandbox token.", 503);
            }
            throw new OtomoException(error?.ErrorCode ?? "sandbox_error", error?.Message ?? $"sandboxd answered {status}.", status >= 500 ? 502 : status);
        }
    }

    /// <summary><c>/v1/browser/*</c> and <c>/v1/screen</c> (spec 10 §5.1).</summary>
    private sealed class BrowserClient(SandboxdClient client) : ISandboxBrowser
    {
        public Task<BrowserStartResult> StartAsync(string mode, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/start", new BrowserStartRequest(mode), Json.BrowserStartRequest, Json.BrowserStartResult, ct);

        public async Task StopAsync(CancellationToken ct)
        {
            using var response = await client.SendAsync(() => new HttpRequestMessage(HttpMethod.Post, "v1/browser/stop"), HttpCompletionOption.ResponseContentRead, ct);
        }

        public Task<BrowserState> StateAsync(CancellationToken ct) => client.GetJsonAsync("v1/browser/state", Json.BrowserState, ct);

        public Task<BrowserNavigateResult> NavigateAsync(BrowserNavigateRequest request, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/navigate", request, Json.BrowserNavigateRequest, Json.BrowserNavigateResult, ct);

        public Task<BrowserSnapshotResult> SnapshotAsync(BrowserSnapshotRequest request, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/snapshot", request, Json.BrowserSnapshotRequest, Json.BrowserSnapshotResult, ct);

        public Task<BrowserActResult> ActAsync(BrowserActRequest request, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/act", request, Json.BrowserActRequest, Json.BrowserActResult, ct);

        public async Task<byte[]> ScreenshotAsync(BrowserScreenshotRequest request, CancellationToken ct)
        {
            using var response = await client.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Post, "v1/browser/screenshot") { Content = JsonContent.Create(request, Json.BrowserScreenshotRequest) },
                HttpCompletionOption.ResponseContentRead, ct);
            return await response.Content.ReadAsByteArrayAsync(ct);
        }

        public Task<BrowserTabsResult> TabsAsync(BrowserTabsRequest request, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/tabs", request, Json.BrowserTabsRequest, Json.BrowserTabsResult, ct);

        public Task<BrowserEvaluateResult> EvaluateAsync(BrowserEvaluateRequest request, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/evaluate", request, Json.BrowserEvaluateRequest, Json.BrowserEvaluateResult, ct);

        public Task<BrowserDownloadResult> DownloadAsync(BrowserDownloadRequest request, CancellationToken ct) =>
            client.PostJsonAsync("v1/browser/download", request, Json.BrowserDownloadRequest, Json.BrowserDownloadResult, ct);

        public Task<WebSocket> ConnectScreenAsync(CancellationToken ct) => client.ConnectWebSocketAsync("v1/screen", [], ct);

        public Task<WebSocket> WatchScreenAsync(CancellationToken ct) => client.ConnectWebSocketAsync("v1/screen?watch=1", [], ct);

        public async Task<byte[]> ScreenSnapshotAsync(int maxWidth, CancellationToken ct)
        {
            var width = Math.Clamp(maxWidth, 64, 640).ToString(CultureInfo.InvariantCulture);
            using var response = await client.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Get, $"v1/screen/snapshot?width={width}"), HttpCompletionOption.ResponseContentRead, ct);
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
    }

    private static OtomoException Unavailable(Exception ex) =>
        new("sandbox_unavailable", "The sandbox does not answer: " + ex.Message, 503, ex);

    private static string Q(string value) => Uri.EscapeDataString(value);

    /// <summary>Keeps the response alive as long as its body stream.</summary>
    private sealed class ResponseStream(HttpResponseMessage response, Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                response.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
