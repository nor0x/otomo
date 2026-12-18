using System.Buffers;
using System.Net.WebSockets;

namespace Otomo.Server.Sandboxes;

/// <summary>Copies frames both ways between two WebSockets until one side closes, then closes the other.</summary>
public static class WebSocketRelay
{
    public static Task RunAsync(WebSocket client, WebSocket upstream, Action? onFrame, CancellationToken ct) =>
        RunAsync(client, upstream, onFrame, fromClient: null, ct);

    /// <summary>
    /// Like <see cref="RunAsync(WebSocket, WebSocket, Action?, CancellationToken)"/>; <paramref name="fromClient"/> decides
    /// per message whether the client's message goes upstream (e.g. screen input only from the lease holder). Dropped
    /// messages are read and discarded.
    /// </summary>
    public static async Task RunAsync(WebSocket client, WebSocket upstream, Action? onFrame, Func<WebSocketMessageType, bool>? fromClient, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(upstream);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var toUpstream = PumpAsync(client, upstream, onFrame, fromClient, stop.Token);
        var toClient = PumpAsync(upstream, client, onFrame, null, stop.Token);
        var first = await Task.WhenAny(toUpstream, toClient);
        var (status, description) = await first;
        await stop.CancelAsync();
        await CloseAsync(first == toUpstream ? upstream : client, status, description);
        await CloseAsync(first == toUpstream ? client : upstream, status, description);
        try
        {
            await Task.WhenAll(toUpstream, toClient);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // The other pump stopped because we closed or cancelled it.
        }
    }

    private static async Task<(WebSocketCloseStatus, string?)> PumpAsync(WebSocket from, WebSocket to, Action? onFrame, Func<WebSocketMessageType, bool>? filter,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        bool? forward = null; // decided at a message's first frame
        try
        {
            while (true)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await from.ReceiveAsync(buffer.AsMemory(), ct);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
                {
                    return (WebSocketCloseStatus.EndpointUnavailable, null);
                }
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return (from.CloseStatus ?? WebSocketCloseStatus.NormalClosure, from.CloseStatusDescription);
                }
                onFrame?.Invoke();
                forward ??= filter?.Invoke(result.MessageType) ?? true;
                var send = forward.Value;
                if (result.EndOfMessage)
                {
                    forward = null;
                }
                if (!send)
                {
                    continue;
                }
                try
                {
                    await to.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, ct);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
                {
                    return (WebSocketCloseStatus.EndpointUnavailable, null);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string? description)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
        {
            return;
        }
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await socket.CloseOutputAsync(status == WebSocketCloseStatus.Empty ? WebSocketCloseStatus.NormalClosure : status, description, timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            // Already gone.
        }
    }
}
