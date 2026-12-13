using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Bridge;

/// <summary>
/// The server's end of one bridge WebSocket (spec 09 §5.4): reads request frames from sandboxd, runs each request through
/// the <see cref="BridgeDispatcher"/> with the sandbox's agent identity, and streams the response back. Requests run
/// concurrently; a send lock keeps a <c>body</c> header and its bytes together.
/// </summary>
public sealed partial class BridgeConnection(WebSocket socket, BridgeIdentity identity, BridgeDispatcher dispatcher, ILogger log) : IDisposable
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly ConcurrentDictionary<string, Inbound> _inbound = new(StringComparer.Ordinal);

    /// <summary>Serves the socket until it closes or <paramref name="ct"/> is cancelled.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new List<Task>();
        string? pendingBody = null;
        try
        {
            while (await ReceiveAsync(stop.Token) is { } message)
            {
                if (message.Type == WebSocketMessageType.Binary)
                {
                    if (pendingBody is not null && _inbound.TryGetValue(pendingBody, out var target))
                    {
                        await target.Body.Writer.WriteAsync(message.Data, stop.Token);
                    }
                    pendingBody = null;
                    continue;
                }
                var frame = JsonSerializer.Deserialize(message.Data, SandboxdJsonContext.Default.BridgeFrame);
                if (frame is null)
                {
                    continue;
                }
                switch (frame.Type)
                {
                    case "request":
                        var inbound = new Inbound(frame, CancellationTokenSource.CreateLinkedTokenSource(stop.Token));
                        if (_inbound.TryAdd(frame.Id, inbound))
                        {
                            running.Add(HandleAsync(inbound));
                            running.RemoveAll(t => t.IsCompleted);
                        }
                        break;
                    case "body":
                        pendingBody = frame.Id;
                        break;
                    case "end":
                        if (_inbound.TryGetValue(frame.Id, out var ended))
                        {
                            await ended.Body.Writer.CompleteAsync();
                        }
                        break;
                    case "abort":
                        if (_inbound.TryRemove(frame.Id, out var aborted))
                        {
                            await aborted.Cancel.CancelAsync();
                            await aborted.Body.Writer.CompleteAsync();
                        }
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // Closed.
        }
        finally
        {
            await stop.CancelAsync();
            foreach (var inbound in _inbound.Values)
            {
                await inbound.Body.Writer.CompleteAsync();
            }
            await Task.WhenAll(running);
        }
    }

    private async Task HandleAsync(Inbound inbound)
    {
        await Task.Yield();
        var frame = inbound.Frame;
        var ct = inbound.Cancel.Token;
        try
        {
            var target = frame.Path ?? "/";
            var q = target.IndexOf('?', StringComparison.Ordinal);
            var request = new BridgeRequest(
                frame.Method ?? "GET",
                q < 0 ? target : target[..q],
                q < 0 ? "" : target[q..],
                frame.Headers ?? [],
                inbound.Body.Reader.AsStream(),
                identity);
            BridgeResponse response;
            try
            {
                response = await dispatcher.DispatchAsync(request, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogRouteFailed(ex, request.Method, request.Path);
                response = BridgeResponse.Error(500, "internal_error", "The bridge request failed.");
            }
            await SendAsync(new BridgeFrame { Type = "response", Id = frame.Id, Status = response.Status, Headers = response.Headers.ToDictionary() }, null, ct);
            if (response.WriteBodyAsync is { } write)
            {
                await using var body = new BodyStream(this, frame.Id, ct);
                await write(body, ct);
            }
            await SendAsync(new BridgeFrame { Type = "end", Id = frame.Id }, null, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // Aborted by either side.
        }
        finally
        {
            _inbound.TryRemove(frame.Id, out _);
            inbound.Cancel.Dispose();
        }
    }

    private async Task SendAsync(BridgeFrame frame, ReadOnlyMemory<byte>? body, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(frame, SandboxdJsonContext.Default.BridgeFrame);
        await _send.WaitAsync(ct);
        try
        {
            await socket.SendAsync(json, WebSocketMessageType.Text, true, ct);
            if (body is { } bytes)
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Binary, true, ct);
            }
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task<(WebSocketMessageType Type, byte[] Data)?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var data = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            data.Write(buffer, 0, result.Count);
            if (data.Length > MaxMessageBytes)
            {
                throw new WebSocketException(WebSocketError.Faulted, "Bridge message too large.");
            }
            if (result.EndOfMessage)
            {
                return (result.MessageType, data.ToArray());
            }
        }
    }

    public void Dispose() => _send.Dispose();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bridge route {Method} {Path} failed.")]
    private partial void LogRouteFailed(Exception ex, string method, string path);

    private sealed record Inbound(BridgeFrame Frame, CancellationTokenSource Cancel)
    {
        public Pipe Body { get; } = new();
    }

    /// <summary>Response body writes become <c>body</c> frames.</summary>
    private sealed class BodyStream(BridgeConnection connection, string id, CancellationToken ct) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!buffer.IsEmpty)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellationToken);
                await connection.SendAsync(new BridgeFrame { Type = "body", Id = id }, buffer, linked.Token);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
