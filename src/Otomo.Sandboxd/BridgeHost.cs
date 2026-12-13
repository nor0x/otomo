using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>
/// The host bridge (spec 09 §5.4). The server opens <c>GET /v1/bridge</c> and keeps it open; requests that processes in the
/// sandbox send to <c>127.0.0.1:7001</c> travel over it as frames (<see cref="BridgeFrame"/>), and the responses come back
/// the same way, streamed. One server connection at a time: a new one replaces the old.
/// </summary>
public sealed class BridgeHost(ILogger<BridgeHost> log)
{
    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Transfer-Encoding", "Upgrade", "TE", "Trailer", "Host", "Content-Length",
    };

    private readonly ConcurrentDictionary<string, Exchange> _exchanges = new(StringComparer.Ordinal);
    private Connection? _connection;

    /// <summary>The server's side: <c>GET /v1/bridge</c> (WebSocket, token-authenticated like every API call).</summary>
    public async Task AcceptServerAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await Http.WriteErrorAsync(context, 400, "websocket_required", "The bridge needs a WebSocket.");
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var connection = new Connection(socket);
        var previous = Interlocked.Exchange(ref _connection, connection);
        previous?.Close();
        log.LogInformation("Host bridge connected.");
        try
        {
            await ReadServerFramesAsync(connection, context.RequestAborted);
        }
        finally
        {
            Interlocked.CompareExchange(ref _connection, null, connection);
            foreach (var (id, exchange) in _exchanges)
            {
                if (exchange.Connection == connection && _exchanges.TryRemove(id, out _))
                {
                    exchange.Fail();
                }
            }
            log.LogInformation("Host bridge disconnected.");
        }
    }

    private async Task ReadServerFramesAsync(Connection connection, CancellationToken ct)
    {
        string? pendingBodyId = null;
        while (await WebSocketFrames.ReceiveMessageAsync(connection.Socket, ct) is { } message)
        {
            if (message.Type == WebSocketMessageType.Binary)
            {
                if (pendingBodyId is not null && _exchanges.TryGetValue(pendingBodyId, out var target))
                {
                    await target.Body.Writer.WriteAsync(message.Data, ct);
                }
                pendingBodyId = null;
                continue;
            }
            var frame = JsonSerializer.Deserialize(message.Data, SandboxdJsonContext.Default.BridgeFrame);
            if (frame is null || !_exchanges.TryGetValue(frame.Id, out var exchange))
            {
                continue;
            }
            switch (frame.Type)
            {
                case "response":
                    exchange.Response.TrySetResult(frame);
                    break;
                case "body":
                    pendingBodyId = frame.Id;
                    break;
                case "end":
                    exchange.Body.Writer.TryComplete();
                    break;
                case "abort":
                    exchange.Fail();
                    break;
            }
        }
    }

    /// <summary>The sandbox's side: any request to the bridge listener.</summary>
    public async Task ForwardAsync(HttpContext context)
    {
        var connection = _connection;
        if (connection is null)
        {
            await Http.WriteErrorAsync(context, 503, "bridge_unavailable", "The host bridge is not connected.");
            return;
        }
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var exchange = new Exchange(connection);
        _exchanges[id] = exchange;
        var ct = context.RequestAborted;
        try
        {
            var request = context.Request;
            var headers = request.Headers
                .Where(h => !HopByHop.Contains(h.Key))
                .ToDictionary(h => h.Key, h => h.Value.Select(v => v ?? "").ToArray(), StringComparer.OrdinalIgnoreCase);
            await connection.SendFrameAsync(new BridgeFrame
            {
                Type = "request",
                Id = id,
                Method = request.Method,
                Path = request.Path.Value + request.QueryString.Value,
                Headers = headers,
            }, ct);
            var buffer = new byte[32 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
            {
                await connection.SendBodyAsync(id, buffer.AsMemory(0, read), ct);
            }
            await connection.SendFrameAsync(new BridgeFrame { Type = "end", Id = id }, ct);

            var response = await exchange.Response.Task.WaitAsync(ct);
            context.Response.StatusCode = response.Status ?? 502;
            foreach (var (name, values) in response.Headers ?? [])
            {
                if (!HopByHop.Contains(name))
                {
                    context.Response.Headers[name] = values;
                }
            }
            await context.Response.StartAsync(ct);
            await foreach (var chunk in exchange.Body.Reader.ReadAllAsync(ct))
            {
                await context.Response.Body.WriteAsync(chunk, ct);
                await context.Response.Body.FlushAsync(ct);
            }
        }
        catch (Exception ex) when (ex is BridgeAbortedException or ChannelClosedException)
        {
            if (!context.Response.HasStarted)
            {
                await Http.WriteErrorAsync(context, 502, "bridge_aborted", "The server gave up on the request.");
            }
            else
            {
                context.Abort();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TrySendAsync(connection, new BridgeFrame { Type = "abort", Id = id });
        }
        catch (WebSocketException)
        {
            if (!context.Response.HasStarted)
            {
                await Http.WriteErrorAsync(context, 503, "bridge_unavailable", "The host bridge disconnected.");
            }
        }
        finally
        {
            _exchanges.TryRemove(id, out _);
        }
    }

    private static async Task TrySendAsync(Connection connection, BridgeFrame frame)
    {
        try
        {
            await connection.SendFrameAsync(frame, CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            // The server is gone; nothing to tell.
        }
    }

    private sealed class BridgeAbortedException : Exception;

    private sealed class Exchange(Connection connection)
    {
        public Connection Connection { get; } = connection;
        public TaskCompletionSource<BridgeFrame> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Channel<byte[]> Body { get; } = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        public void Fail()
        {
            Response.TrySetException(new BridgeAbortedException());
            Body.Writer.TryComplete(new BridgeAbortedException());
        }
    }

    private sealed class Connection(WebSocket socket) : IDisposable
    {
        private readonly SemaphoreSlim _send = new(1, 1);

        public WebSocket Socket { get; } = socket;

        public async Task SendFrameAsync(BridgeFrame frame, CancellationToken ct)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(frame, SandboxdJsonContext.Default.BridgeFrame);
            await _send.WaitAsync(ct);
            try
            {
                await Socket.SendAsync(json, WebSocketMessageType.Text, true, ct);
            }
            finally
            {
                _send.Release();
            }
        }

        /// <summary>The <c>body</c> header and its bytes go out together.</summary>
        public async Task SendBodyAsync(string id, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(new BridgeFrame { Type = "body", Id = id }, SandboxdJsonContext.Default.BridgeFrame);
            await _send.WaitAsync(ct);
            try
            {
                await Socket.SendAsync(json, WebSocketMessageType.Text, true, ct);
                await Socket.SendAsync(data, WebSocketMessageType.Binary, true, ct);
            }
            finally
            {
                _send.Release();
            }
        }

        public void Close() => Socket.Abort();

        public void Dispose() => _send.Dispose();
    }
}
