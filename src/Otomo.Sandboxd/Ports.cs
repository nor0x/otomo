using System.Globalization;
using System.Net.WebSockets;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>Listening TCP ports from <c>/proc/net/tcp*</c>, without sandboxd's own listeners.</summary>
public sealed class PortsReader
{
    private const string Listen = "0A";

    public ListeningPort[] Read()
    {
        var inodes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in new[] { "/proc/net/tcp", "/proc/net/tcp6" })
        {
            if (!File.Exists(file))
            {
                continue;
            }
            foreach (var line in File.ReadLines(file).Skip(1))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 10 || parts[3] != Listen)
                {
                    continue;
                }
                var local = parts[1];
                if (!Reachable(local))
                {
                    continue;
                }
                var port = int.Parse(local[(local.IndexOf(':', StringComparison.Ordinal) + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                inodes.TryAdd(parts[9], port);
            }
        }
        var owners = SocketOwners(inodes.Keys.ToHashSet(StringComparer.Ordinal));
        var self = Environment.ProcessId;
        return [.. inodes
            .Where(kv => !owners.TryGetValue(kv.Key, out var o) || o.Pid != self)
            .GroupBy(kv => kv.Value)
            .Select(g => new ListeningPort(g.Key, g.Select(kv => owners.TryGetValue(kv.Key, out var o) ? o.Name : null).FirstOrDefault(n => n is not null)))
            .OrderBy(p => p.Port)];
    }

    /// <summary>
    /// Whether the preview proxy, which connects to <c>127.0.0.1</c>, can reach a listener. IPv4 sockets bound to another
    /// address are left out, such as Docker's embedded DNS resolver on <c>127.0.0.11</c> in user-defined networks.
    /// </summary>
    private static bool Reachable(string local)
    {
        var address = local[..local.IndexOf(':', StringComparison.Ordinal)];
        return address.Length != 8 || address is "00000000" or "0100007F";
    }

    /// <summary>Maps socket inodes to the process that holds them (only processes this user can inspect).</summary>
    private static Dictionary<string, (int Pid, string Name)> SocketOwners(HashSet<string> inodes)
    {
        var owners = new Dictionary<string, (int, string)>(StringComparer.Ordinal);
        if (inodes.Count == 0 || !Directory.Exists("/proc"))
        {
            return owners;
        }
        foreach (var procDir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(procDir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(procDir, "fd")))
                {
                    var target = new FileInfo(fd).LinkTarget;
                    if (target is not null && target.StartsWith("socket:[", StringComparison.Ordinal))
                    {
                        var inode = target[8..^1];
                        if (inodes.Contains(inode))
                        {
                            owners.TryAdd(inode, (pid, File.ReadAllText(Path.Combine(procDir, "comm")).Trim()));
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not ours or gone.
            }
        }
        return owners;
    }
}

/// <summary>
/// <c>/v1/proxy/{port}/{**path}</c>: forwards HTTP and WebSocket requests to <c>127.0.0.1:{port}</c> inside the
/// container. The sandboxd token (Authorization header) is never passed on to the app.
/// </summary>
public sealed class PortProxy : IDisposable
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer", "Transfer-Encoding",
        "Upgrade", "Host", "Authorization", "Content-Length",
    };

    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public async Task ForwardAsync(HttpContext context, int port, string? path)
    {
        if (port is < 1 or > 65535)
        {
            throw SandboxdException.BadRequest("invalid_port", "port must be between 1 and 65535.");
        }
        var target = $"127.0.0.1:{port}/{path}{context.Request.QueryString}";
        if (context.WebSockets.IsWebSocketRequest)
        {
            await ForwardWebSocketAsync(context, new Uri("ws://" + target));
            return;
        }
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), "http://" + target);
        if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
        {
            request.Content = new StreamContent(context.Request.Body);
        }
        foreach (var (name, values) in context.Request.Headers)
        {
            if (HopByHop.Contains(name))
            {
                continue;
            }
            if (!request.Headers.TryAddWithoutValidation(name, values.ToArray()) && request.Content is not null)
            {
                request.Content.Headers.TryAddWithoutValidation(name, values.ToArray());
            }
        }
        request.Headers.Host = $"localhost:{port}";

        HttpResponseMessage response;
        try
        {
            response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }
        catch (HttpRequestException ex)
        {
            throw new SandboxdException(502, "port_unreachable", $"Nothing answers on port {port}: {ex.Message}");
        }
        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (!HopByHop.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.Headers[name] = values.ToArray();
                }
            }
            await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
            await body.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static async Task ForwardWebSocketAsync(HttpContext context, Uri target)
    {
        using var upstream = new ClientWebSocket();
        foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols)
        {
            upstream.Options.AddSubProtocol(protocol);
        }
        try
        {
            await upstream.ConnectAsync(target, context.RequestAborted);
        }
        catch (WebSocketException ex)
        {
            throw new SandboxdException(502, "port_unreachable", $"The WebSocket on {target.Authority} could not be opened: {ex.Message}");
        }
        using var downstream = await context.WebSockets.AcceptWebSocketAsync(upstream.SubProtocol);
        await WebSocketRelay.RunAsync(downstream, upstream, context.RequestAborted);
    }

    public void Dispose() => _client.Dispose();
}

/// <summary>Copies messages between two WebSockets until either side closes.</summary>
internal static class WebSocketRelay
{
    public static async Task RunAsync(WebSocket a, WebSocket b, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ab = PumpAsync(a, b, stop.Token);
        var ba = PumpAsync(b, a, stop.Token);
        await Task.WhenAny(ab, ba);
        await stop.CancelAsync();
        foreach (var socket in new[] { a, b })
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                catch (WebSocketException)
                {
                    // Already gone.
                }
            }
        }
    }

    private static async Task PumpAsync(WebSocket from, WebSocket to, CancellationToken ct)
    {
        var buffer = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var result = await from.ReceiveAsync(buffer.AsMemory(), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }
                await to.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, ct);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // One side went away.
        }
    }
}
