using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandbox.Tests;

/// <summary>
/// A terminal WebSocket client for tests (spec 09 §5.3): collects terminal output, sends keystrokes and control frames,
/// and records the <c>exit</c> control message.
/// </summary>
public sealed class TerminalTestClient : IAsyncDisposable
{
    private readonly ClientWebSocket _socket = new();
    private readonly StringBuilder _output = new();
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task _reader = Task.CompletedTask;

    public TerminalControl? Exit { get; private set; }
    public bool Closed { get; private set; }

    public string Output
    {
        get
        {
            lock (_gate)
            {
                return _output.ToString();
            }
        }
    }

    public static async Task<TerminalTestClient> ConnectAsync(Uri uri, string? token, CancellationToken ct)
    {
        var client = new TerminalTestClient();
        if (token is not null)
        {
            client._socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        }
        await client._socket.ConnectAsync(uri, ct);
        client._reader = Task.Run(client.ReadAsync, CancellationToken.None);
        return client;
    }

    public Task SendAsync(string keys, CancellationToken ct) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(keys), WebSocketMessageType.Binary, true, ct);

    public Task ResizeAsync(int cols, int rows, CancellationToken ct) =>
        _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new TerminalControl { Type = "resize", Cols = cols, Rows = rows }, SandboxdJsonContext.Default.TerminalControl),
            WebSocketMessageType.Text, true, ct);

    /// <summary>Waits until the output (with escape sequences removed) contains <paramref name="text"/>.</summary>
    public async Task WaitForAsync(string text, CancellationToken ct, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!Plain(Output).Contains(text, StringComparison.Ordinal))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Terminal output did not contain '{text}'. Output:\n{Plain(Output)}");
            }
            await Task.Delay(50, ct);
        }
    }

    public async Task WaitForExitAsync(CancellationToken ct, int timeoutSeconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (Exit is null && !Closed)
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The terminal did not exit.");
            }
            await Task.Delay(50, ct);
        }
    }

    /// <summary>Removes ANSI escape sequences, so tests can match the text a user sees.</summary>
    public static string Plain(string output) =>
        System.Text.RegularExpressions.Regex.Replace(output, @"\x1b(\[[0-9;?<>=]*[ -/]*[@-~]|\][^\x07\x1b]*(\x07|\x1b\\)|[()][0-9A-Za-z]|[=>78DMEc])", "");

    private async Task ReadAsync()
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, _stop.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }
                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var control = JsonSerializer.Deserialize(message.ToArray(), SandboxdJsonContext.Default.TerminalControl);
                    if (control?.Type == "exit")
                    {
                        Exit = control;
                    }
                }
                else
                {
                    lock (_gate)
                    {
                        _output.Append(Encoding.UTF8.GetString(message.ToArray()));
                    }
                }
                message.SetLength(0);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException)
        {
            // Closed.
        }
        Closed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is WebSocketException or TimeoutException)
            {
                // Gone already.
            }
        }
        await _stop.CancelAsync();
        try
        {
            await _reader;
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        _socket.Dispose();
        _stop.Dispose();
    }

    /// <summary>
    /// Edits a file with vim through the terminal (spec 09 SB-04): insert text, leave insert mode, write and quit.
    /// <paramref name="fileName"/> is relative to the workspace.
    /// </summary>
    public static async Task RunVimScenarioAsync(Uri terminalUri, string? token, string fileName, CancellationToken ct)
    {
        await using var terminal = await ConnectAsync(terminalUri, token, ct);
        await terminal.SendAsync("echo ready-$((40+2))\r", ct);
        await terminal.WaitForAsync("ready-42", ct);
        await terminal.SendAsync($"vim -u NONE -N {fileName}\r", ct);
        await terminal.WaitForAsync(fileName + "\"", ct); // vim's status line: "name" [New]
        await terminal.SendAsync("ihello from vim", ct);
        await terminal.SendAsync("\u001b", ct);
        await terminal.SendAsync(":wq\r", ct);
        // Keys typed while vim exits are lost; wait until it has written the file.
        await terminal.WaitForAsync("written", ct);
        await Task.Delay(300, ct);
        await terminal.SendAsync("echo done-$((1+1))\r", ct);
        await terminal.WaitForAsync("done-2", ct);
    }
}
