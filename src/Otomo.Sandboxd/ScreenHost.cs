using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>
/// The live view's screen (spec 10 §5.3): <c>GET /v1/screen</c> streams the virtual display as JPEG frames and injects
/// the input it receives. One capture serves every open stream: <c>ffmpeg -f x11grab</c> at up to 10 fps, with
/// <c>mpdecimate</c> so frames are sent only when the screen changed, encoded as MJPEG (<c>-q:v 6</c>, about quality 70)
/// in a multipart stream. It runs while at least one stream is open; a new stream gets the latest frame at once.
/// Input goes to one long-running <c>xdotool -</c> (mouse and keys) and to <c>xdotool type</c> for text.
/// </summary>
public sealed partial class ScreenHost(BrowserHost browser, Launcher launcher, ILogger<ScreenHost> log) : IDisposable
{
    public const int FramesPerSecond = 10;
    public const int JpegQScale = 6;
    private const int MaxFrameBytes = 8 * 1024 * 1024;
    private const int MaxInputBytes = 8 * 1024;

    private readonly object _gate = new();
    private readonly List<Channel<byte[]>> _subscribers = [];
    private readonly SemaphoreSlim _input = new(1, 1);
    private Process? _capture;
    private byte[]? _latest;
    private Process? _xdotool;

    /// <summary>The ffmpeg arguments; spec 10 §9.1 records why (measured fps and CPU).</summary>
    public string[] CaptureArgs =>
    [
        "ffmpeg", "-loglevel", "error", "-nostdin",
        "-f", "x11grab", "-draw_mouse", "1", "-framerate", FramesPerSecond.ToString(CultureInfo.InvariantCulture),
        "-video_size", $"{BrowserApi.ScreenWidth}x{BrowserApi.ScreenHeight}", "-i", browser.Display,
        "-vf", "mpdecimate", "-fps_mode", "vfr",
        "-c:v", "mjpeg", "-q:v", JpegQScale.ToString(CultureInfo.InvariantCulture), "-f", "mpjpeg", "-",
    ];

    /// <summary>Widest snapshot (spec 26 §6.8): home pages show screens small.</summary>
    public const int MaxSnapshotWidth = 640;

    /// <summary>The ffmpeg arguments of one snapshot: a single frame, scaled down to <paramref name="width"/> at most.</summary>
    public string[] SnapshotArgs(int width) =>
    [
        "ffmpeg", "-loglevel", "error", "-nostdin",
        "-f", "x11grab", "-draw_mouse", "0", "-video_size", $"{BrowserApi.ScreenWidth}x{BrowserApi.ScreenHeight}", "-i", browser.Display,
        "-frames:v", "1", "-vf", $"scale='min({width},iw)':-2",
        "-c:v", "mjpeg", "-q:v", JpegQScale.ToString(CultureInfo.InvariantCulture), "-f", "image2pipe", "-",
    ];

    /// <summary>
    /// <c>GET /v1/screen/snapshot?width=</c> (spec 26 HD-04): one JPEG of the display, at most 640 px wide. It never
    /// starts the display: without one it answers <c>display_unavailable</c> or <c>display_not_running</c>. The server
    /// does not count it as activity, so watching a screen on the home page lets a sandbox go idle.
    /// </summary>
    public async Task SnapshotAsync(HttpContext context)
    {
        if (!browser.HasDesktop)
        {
            throw SandboxdException.Conflict("display_unavailable", "This sandbox's image has no desktop.");
        }
        if (!browser.DisplayRunning)
        {
            throw SandboxdException.Conflict("display_not_running", "The display is not running.");
        }
        var width = (int)Math.Clamp(Http.QueryLong(context, "width", MaxSnapshotWidth), 64, MaxSnapshotWidth);
        var ct = context.RequestAborted;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var info = launcher.Create(SnapshotArgs(width), null, new Dictionary<string, string> { ["DISPLAY"] = browser.Display });
        using var process = Process.Start(info) ?? throw new SandboxdException(500, "capture_failed", "ffmpeg did not start.");
        process.StandardInput.Close();
        _ = Task.Run(() => DrainAsync(process.StandardError), CancellationToken.None);
        byte[] jpeg;
        try
        {
            using var buffer = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(buffer, timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            jpeg = buffer.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Launcher.KillTree(process);
            throw new SandboxdException(504, "capture_timeout", "The snapshot took too long.");
        }
        if (process.ExitCode != 0 || jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
        {
            throw new SandboxdException(500, "capture_failed", "The display could not be captured.");
        }
        context.Response.ContentType = "image/jpeg";
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.Body.WriteAsync(jpeg, ct);
    }

    public async Task AcceptAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            throw SandboxdException.BadRequest("websocket_required", "This endpoint needs a WebSocket.");
        }
        if (!browser.HasDesktop)
        {
            throw SandboxdException.Conflict("display_unavailable", "This sandbox's image has no desktop for a live view.");
        }
        if (!browser.DisplayRunning)
        {
            throw SandboxdException.Conflict("display_not_running", "The display is not running. Start the browser in headful mode first.");
        }
        // `?watch=1` (spec 26 §6.8): a view-only stream, whose input is dropped.
        var watchOnly = context.Request.Query["watch"] == "1";
        var ct = context.RequestAborted;
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var frames = Subscribe();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sender = SendFramesAsync(socket, frames.Reader, stop.Token);
        try
        {
            while (await WebSocketFrames.ReceiveMessageAsync(socket, stop.Token) is { } message)
            {
                if (!watchOnly && message.Type == WebSocketMessageType.Text && message.Data.Length <= MaxInputBytes)
                {
                    await InjectAsync(message.Data, stop.Token);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
        {
            // The client went away.
        }
        finally
        {
            Unsubscribe(frames);
            await stop.CancelAsync();
            await sender;
        }
        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WebSocketException or IOException)
            {
                // Gone.
            }
        }
    }

    private static async Task SendFramesAsync(WebSocket socket, ChannelReader<byte[]> frames, CancellationToken ct)
    {
        try
        {
            await foreach (var jpeg in frames.ReadAllAsync(ct))
            {
                var message = new byte[jpeg.Length + 1];
                message[0] = BrowserApi.JpegFrame;
                jpeg.CopyTo(message, 1);
                await socket.SendAsync(message, WebSocketMessageType.Binary, true, ct);
            }
            // The capture ended (the display stopped): end the stream.
            if (socket.State == WebSocketState.Open)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "capture ended", CancellationToken.None);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            // Closed.
        }
    }

    // ---- capture ------------------------------------------------------------------------------------------------------

    private Channel<byte[]> Subscribe()
    {
        // A slow client loses old frames, never the newest one.
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_gate)
        {
            _subscribers.Add(channel);
            if (_latest is { } latest)
            {
                channel.Writer.TryWrite(latest);
            }
            if (_capture is null || _capture.HasExited)
            {
                StartCapture();
            }
        }
        return channel;
    }

    private void Unsubscribe(Channel<byte[]> channel)
    {
        lock (_gate)
        {
            _subscribers.Remove(channel);
            channel.Writer.TryComplete();
            if (_subscribers.Count == 0)
            {
                StopCapture();
            }
        }
    }

    /// <summary>Under the lock.</summary>
    private void StartCapture()
    {
        var info = launcher.Create(CaptureArgs, null, new Dictionary<string, string> { ["DISPLAY"] = browser.Display });
        var process = Process.Start(info) ?? throw new SandboxdException(500, "capture_failed", "ffmpeg did not start.");
        process.StandardInput.Close();
        _capture = process;
        _latest = null;
        _ = Task.Run(() => DrainAsync(process.StandardError), CancellationToken.None);
        _ = Task.Run(() => ReadFramesAsync(process), CancellationToken.None);
    }

    /// <summary>Under the lock.</summary>
    private void StopCapture()
    {
        if (_capture is { } process)
        {
            Launcher.KillTree(process);
            process.Dispose();
            _capture = null;
        }
        _latest = null;
    }

    private async Task DrainAsync(StreamReader stderr)
    {
        try
        {
            while (await stderr.ReadLineAsync() is { } line)
            {
                LogCaptureError(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Ended.
        }
    }

    /// <summary>Reads the multipart MJPEG stream (<c>--ffmpeg</c> parts with a <c>Content-length</c>) and fans the frames out.</summary>
    private async Task ReadFramesAsync(Process process)
    {
        var stream = new BufferedStream(process.StandardOutput.BaseStream, 64 * 1024);
        try
        {
            while (true)
            {
                var length = -1;
                while (await ReadLineAsync(stream) is { } line)
                {
                    if (line.Length == 0 && length >= 0)
                    {
                        break;
                    }
                    if (line.StartsWith("Content-length:", StringComparison.OrdinalIgnoreCase))
                    {
                        length = int.Parse(line.AsSpan(15).Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
                    }
                }
                if (length is < 0 or > MaxFrameBytes)
                {
                    break;
                }
                var jpeg = new byte[length];
                await stream.ReadExactlyAsync(jpeg);
                lock (_gate)
                {
                    if (_capture != process)
                    {
                        return;
                    }
                    _latest = jpeg;
                    foreach (var subscriber in _subscribers)
                    {
                        subscriber.Writer.TryWrite(jpeg);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or FormatException or OverflowException or InvalidOperationException)
        {
            // ffmpeg ended or was stopped.
        }
        lock (_gate)
        {
            if (_capture == process)
            {
                // It ended by itself (e.g. the display stopped): close the streams; the next one starts a new capture.
                LogCaptureEnded();
                foreach (var subscriber in _subscribers)
                {
                    subscriber.Writer.TryComplete();
                }
                _capture.Dispose();
                _capture = null;
                _latest = null;
            }
        }
    }

    /// <summary>One ASCII header line without its line break; null at the end of the stream.</summary>
    private static async Task<string?> ReadLineAsync(Stream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one) == 0)
            {
                return line.Length > 0 ? line.ToString() : null;
            }
            if (one[0] == '\n')
            {
                return line.ToString().TrimEnd('\r');
            }
            if (line.Length > 1024)
            {
                throw new FormatException("A header line is too long.");
            }
            line.Append((char)one[0]);
        }
    }

    // ---- input --------------------------------------------------------------------------------------------------------

    private async Task InjectAsync(byte[] data, CancellationToken ct)
    {
        ScreenInput? input;
        try
        {
            input = JsonSerializer.Deserialize(data, SandboxdJsonContext.Default.ScreenInput);
        }
        catch (JsonException)
        {
            return; // not input: ignored
        }
        if (input is null || ScreenInputCommands.Translate(input, BrowserApi.ScreenWidth, BrowserApi.ScreenHeight) is not { } command)
        {
            return;
        }
        await _input.WaitAsync(ct);
        try
        {
            if (command.Script.Count > 0)
            {
                var xdotool = Xdotool();
                foreach (var line in command.Script)
                {
                    await xdotool.StandardInput.WriteLineAsync(line.AsMemory(), ct);
                }
                await xdotool.StandardInput.FlushAsync(ct);
            }
            if (command.TypeText is { } text)
            {
                using var type = Process.Start(launcher.Create(["xdotool", "type", "--delay", "0", "--", text], null, new Dictionary<string, string> { ["DISPLAY"] = browser.Display }));
                if (type is not null)
                {
                    type.StandardInput.Close();
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    try
                    {
                        await type.WaitForExitAsync(timeout.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        Launcher.KillTree(type);
                    }
                }
            }
        }
        catch (IOException ex)
        {
            // xdotool died; the next input starts a new one.
            LogInputFailed(ex.Message);
            _xdotool = null;
        }
        finally
        {
            _input.Release();
        }
    }

    /// <summary>Under the input lock.</summary>
    private Process Xdotool()
    {
        if (_xdotool is { HasExited: false } running)
        {
            return running;
        }
        _xdotool?.Dispose();
        var info = launcher.Create(["xdotool", "-"], null, new Dictionary<string, string> { ["DISPLAY"] = browser.Display });
        var process = Process.Start(info) ?? throw new SandboxdException(500, "input_failed", "xdotool did not start.");
        _ = Task.Run(() => DrainAsync(process.StandardError), CancellationToken.None);
        _ = Task.Run(() => DrainAsync(process.StandardOutput), CancellationToken.None);
        _xdotool = process;
        return process;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryComplete();
            }
            _subscribers.Clear();
            StopCapture();
        }
        if (_xdotool is { } xdotool)
        {
            Launcher.KillTree(xdotool);
            xdotool.Dispose();
            _xdotool = null;
        }
        _input.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Screen: {Line}")]
    private partial void LogCaptureError(string line);

    [LoggerMessage(Level = LogLevel.Information, Message = "The screen capture ended")]
    private partial void LogCaptureEnded();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Screen input failed: {Error}")]
    private partial void LogInputFailed(string error);
}

internal static class ScreenEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/screen", c => c.Service<ScreenHost>().AcceptAsync(c));
        v1.MapGet("/screen/snapshot", c => c.Service<ScreenHost>().SnapshotAsync(c));
    }
}
