using System.Net.WebSockets;

namespace Otomo.Sandboxd;

internal sealed record WebSocketMessage(WebSocketMessageType Type, byte[] Data);

internal static class WebSocketFrames
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    /// <summary>Reads one whole message; null when the peer closed.</summary>
    public static async Task<WebSocketMessage?> ReceiveMessageAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var data = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            }
            catch (WebSocketException)
            {
                return null;
            }
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                }
                return null;
            }
            data.Write(buffer, 0, result.Count);
            if (data.Length > MaxMessageBytes)
            {
                throw new WebSocketException(WebSocketError.Faulted, "Message too large.");
            }
            if (result.EndOfMessage)
            {
                return new WebSocketMessage(result.MessageType, data.ToArray());
            }
        }
    }
}

/// <summary>A write-only stream that sends each write as one binary WebSocket message.</summary>
internal sealed class WebSocketBinaryStream(WebSocket socket, SemaphoreSlim? sendLock = null) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return;
        }
        if (sendLock is not null)
        {
            await sendLock.WaitAsync(cancellationToken);
        }
        try
        {
            await socket.SendAsync(buffer, WebSocketMessageType.Binary, true, cancellationToken);
        }
        finally
        {
            sendLock?.Release();
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Use WriteAsync.");
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
