using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Otomo.Sandbox.Contracts;

namespace Otomo.Sandboxd;

/// <summary>
/// Terminals (spec 09 §5.3): each terminal is a tmux session on sandboxd's own tmux socket, so it survives
/// disconnects, keeps scrollback and can be attached by several clients. A WebSocket is connected to its session with a
/// tmux control-mode client over plain pipes (<c>tmux -C attach</c>): <c>%output</c> notifications are unescaped and
/// sent as binary frames, input frames become <c>send-keys -H</c>, resizes <c>refresh-client -C</c>.
/// </summary>
public sealed partial class TerminalManager(SandboxdOptions options, Launcher launcher, ILogger<TerminalManager> log) : IDisposable
{
    public const string DefaultCommand = "bash -l";
    private const int MaxSendKeysBytes = 256;

    public string SocketPath => Path.Combine(options.StateDir, "tmux.sock");

    public static bool IsValidName(string name) => SessionName().IsMatch(name);

    public async Task<TerminalSessionInfo[]> ListAsync(CancellationToken ct)
    {
        var (code, output, _) = await TmuxAsync(["list-sessions", "-F", "#{session_name}\t#{session_created}\t#{session_attached}\t#{@otomo-command}"], ct);
        if (code != 0)
        {
            return []; // no server, no sessions
        }
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t'))
            .Where(p => p.Length >= 3)
            .Select(p => new TerminalSessionInfo(
                p[0],
                p.Length > 3 && p[3].Length > 0 ? p[3] : DefaultCommand,
                DateTimeOffset.FromUnixTimeSeconds(long.Parse(p[1], CultureInfo.InvariantCulture)),
                int.Parse(p[2], CultureInfo.InvariantCulture) > 0))
            .OrderBy(s => s.CreatedAt)];
    }

    public async Task KillAsync(string session, CancellationToken ct)
    {
        RequireName(session);
        var (code, _, _) = await TmuxAsync(["kill-session", "-t", "=" + session], ct);
        if (code != 0)
        {
            throw SandboxdException.NotFound("terminal_not_found", $"Terminal '{session}' does not exist.");
        }
    }

    /// <summary><c>GET /v1/pty/{session}</c>: creates the session if needed and attaches the WebSocket to it.</summary>
    public async Task AttachAsync(HttpContext context, string session)
    {
        RequireName(session);
        if (!context.WebSockets.IsWebSocketRequest)
        {
            throw SandboxdException.BadRequest("websocket_required", "This endpoint needs a WebSocket.");
        }
        var cols = (int)Math.Clamp(Http.QueryLong(context, "cols", 80), 10, 1000);
        var rows = (int)Math.Clamp(Http.QueryLong(context, "rows", 24), 5, 500);
        var ct = context.RequestAborted;
        Directory.CreateDirectory(options.TerminalDir);
        if (!await ExistsAsync(session, ct))
        {
            var envFiles = launcher.CheckEnvFiles(context.Request.Query["envFile"].OfType<string>().Select(ParseEnvFile));
            await CreateAsync(session, Http.Query(context, "command") ?? DefaultCommand, envFiles, cols, rows, ct);
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var client = Process.Start(TmuxStartInfo(["-C", "attach-session", "-t", "=" + session]))
            ?? throw new SandboxdException("tmux could not be started.");
        using var attachment = new Attachment(session, socket, client, cols, rows, log);
        Task socketReader;
        try
        {
            socketReader = await attachment.RunAsync(ct);
        }
        finally
        {
            Launcher.KillTree(client);
        }
        if (!await ExistsAsync(session, CancellationToken.None) && socket.State == WebSocketState.Open)
        {
            var exit = Path.Combine(options.TerminalDir, session + ".exit");
            var code = File.Exists(exit) && int.TryParse(File.ReadAllText(exit).Trim(), CultureInfo.InvariantCulture, out var c) ? c : 0;
            var json = JsonSerializer.SerializeToUtf8Bytes(new TerminalControl { Type = "exit", Code = code }, SandboxdJsonContext.Default.TerminalControl);
            await socket.SendAsync(json, WebSocketMessageType.Text, true, CancellationToken.None);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "exited", CancellationToken.None);
        }
        else if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        try
        {
            // Wait for the client's close frame (the reader ends on it).
            await socketReader.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or WebSocketException or IOException)
        {
            // The client did not answer the close; the connection ends anyway.
        }
    }

    private async Task<bool> ExistsAsync(string session, CancellationToken ct) =>
        (await TmuxAsync(["has-session", "-t", "=" + session], ct)).Code == 0;

    /// <summary><c>VAR:/path</c> from the <c>envFile</c> query parameter.</summary>
    private static KeyValuePair<string, string> ParseEnvFile(string value)
    {
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == value.Length - 1)
        {
            throw SandboxdException.BadRequest("invalid_request", "envFile must be VARIABLE:/path.");
        }
        return new(value[..colon], value[(colon + 1)..]);
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private async Task CreateAsync(string session, string command, IReadOnlyDictionary<string, string> envFiles, int cols, int rows, CancellationToken ct)
    {
        var exit = Path.Combine(options.TerminalDir, session + ".exit");
        File.Delete(exit);
        // Spec 28 §5.2: the terminal's own shell reads env files, so their values never pass through sandboxd or tmux
        // arguments; @otomo-command (the listing) keeps the plain command.
        var prefix = string.Concat(envFiles.Select(e => $"{e.Key}=\"$(cat {Quote(e.Value)})\"; export {e.Key}; "));
        var wrapped = $"{prefix}{command}; echo $? > {Quote(exit)}";
        var (code, _, error) = await TmuxAsync(
        [
            "start-server", ";",
            "set-option", "-g", "history-limit", "20000", ";",
            "set-option", "-g", "status", "off", ";",
            "new-session", "-d", "-s", session, "-x", cols.ToString(CultureInfo.InvariantCulture), "-y", rows.ToString(CultureInfo.InvariantCulture),
            "-c", options.Workspace, wrapped, ";",
            "set-option", "-t", "=" + session + ":", "@otomo-command", command,
        ], ct);
        if (code != 0 && !await ExistsAsync(session, ct))
        {
            throw new SandboxdException(500, "terminal_start_failed", "tmux could not start the terminal: " + error.Trim());
        }
    }

    private ProcessStartInfo TmuxStartInfo(IReadOnlyList<string> args)
    {
        var info = launcher.Create(["tmux", "-S", SocketPath, .. args], options.Workspace, null);
        info.Environment["TERM"] = "xterm-256color";
        info.Environment.Remove("TMUX");
        return info;
    }

    private async Task<(int Code, string Output, string Error)> TmuxAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        Directory.CreateDirectory(options.StateDir);
        using var process = Process.Start(TmuxStartInfo(args)) ?? throw new SandboxdException("tmux could not be started.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output, await error);
    }

    private static void RequireName(string session)
    {
        if (!IsValidName(session))
        {
            throw SandboxdException.BadRequest("invalid_session", "Terminal names have 1 to 32 lowercase letters, digits or dashes.");
        }
    }

    /// <summary>Stops the tmux server when sandboxd stops (inside a container everything stops with it anyway).</summary>
    public void Dispose()
    {
        try
        {
            using var process = Process.Start(TmuxStartInfo(["kill-server"]));
            process?.WaitForExit(2000);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or SandboxdException or InvalidOperationException)
        {
            // No tmux, nothing to stop.
        }
    }

    [GeneratedRegex("^[a-z0-9-]{1,32}$")]
    private static partial Regex SessionName();

    /// <summary>One WebSocket attached to one session through a control-mode client.</summary>
    private sealed class Attachment(string session, WebSocket socket, Process client, int cols, int rows, ILogger log) : IDisposable
    {
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private readonly SemaphoreSlim _commandLock = new(1, 1);
        private readonly Lock _gate = new();

        // Replies of our own commands arrive as %begin/%end blocks in the order the commands were sent.
        private readonly Queue<Action<List<byte[]>>> _replies = new();

        /// <summary>Runs until the client or the session ends; returns the socket reader, which ends with the client's close.</summary>
        public async Task<Task> RunAsync(CancellationToken ct)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[]? scrollback = null;
            string? cursor = null;

            // Size first, then the screen and scrollback, then the cursor. Output notifications before the capture's
            // reply are already part of the capture and are dropped.
            try
            {
                await CommandAsync($"refresh-client -C {cols}x{rows}", _ => { }, stop.Token);
                await CommandAsync($"capture-pane -p -e -J -S - -E - -t ={session}:", lines => scrollback = Join(lines), stop.Token);
                await CommandAsync($"display-message -p -t ={session}: '#{{cursor_x}} #{{cursor_y}}'", lines =>
                {
                    cursor = lines.Count > 0 ? Encoding.UTF8.GetString(lines[0]) : null;
                    ready.TrySetResult();
                }, stop.Token);
            }
            catch (IOException)
            {
                return Task.CompletedTask; // the session ended before the client attached
            }

            var reader = Task.Run(() => ReadControlAsync(ready, () => (scrollback, cursor), stop.Token), stop.Token);
            // Not cancelled with the control reader: cancelling a pending receive would abort the WebSocket.
            var writer = Task.Run(() => ReadSocketAsync(ct), CancellationToken.None);
            await Task.WhenAny(reader, writer);
            await stop.CancelAsync();
            try
            {
                await reader;
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException)
            {
                // Closing.
            }
            return writer;
        }

        private async Task ReadSocketAsync(CancellationToken ct)
        {
            while (true)
            {
                var message = await WebSocketFrames.ReceiveMessageAsync(socket, ct);
                if (message is null)
                {
                    return;
                }
                if (message.Type == WebSocketMessageType.Binary)
                {
                    for (var i = 0; i < message.Data.Length; i += MaxSendKeysBytes)
                    {
                        var chunk = message.Data.AsSpan(i, Math.Min(MaxSendKeysBytes, message.Data.Length - i));
                        var hex = new StringBuilder("send-keys -H -t =").Append(session).Append(':');
                        foreach (var b in chunk)
                        {
                            hex.Append(' ').Append(b.ToString("x2", CultureInfo.InvariantCulture));
                        }
                        await CommandAsync(hex.ToString(), _ => { }, ct);
                    }
                }
                else
                {
                    TerminalControl? control = null;
                    try
                    {
                        control = JsonSerializer.Deserialize(message.Data, SandboxdJsonContext.Default.TerminalControl);
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed control frames.
                    }
                    if (control is { Type: "resize", Cols: { } c, Rows: { } r } && c is >= 10 and <= 1000 && r is >= 5 and <= 500)
                    {
                        await CommandAsync($"refresh-client -C {c}x{r}", _ => { }, ct);
                    }
                }
            }
        }

        private async Task ReadControlAsync(TaskCompletionSource ready, Func<(byte[]? Scrollback, string? Cursor)> initial, CancellationToken ct)
        {
            var stdout = client.StandardOutput.BaseStream;
            var pending = new MemoryStream();
            var buffer = new byte[32 * 1024];
            List<byte[]>? block = null;
            var ownBlock = false;
            var live = false;
            while (true)
            {
                var read = await stdout.ReadAsync(buffer, ct);
                if (read == 0)
                {
                    return; // %exit or the client ended
                }
                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                    {
                        continue;
                    }
                    pending.Write(buffer, start, i - start);
                    start = i + 1;
                    var line = pending.ToArray();
                    pending.SetLength(0);

                    if (block is not null)
                    {
                        if (StartsWith(line, "%end ") || StartsWith(line, "%error "))
                        {
                            if (ownBlock)
                            {
                                Action<List<byte[]>>? handler;
                                lock (_gate)
                                {
                                    _replies.TryDequeue(out handler);
                                }
                                if (StartsWith(line, "%error "))
                                {
                                    log.LogDebug("tmux command for {Session} failed: {Error}", session, Encoding.UTF8.GetString(block.SelectMany(b => b).ToArray()));
                                    block.Clear();
                                }
                                handler?.Invoke(block);
                            }
                            block = null;
                            if (!live && ready.Task.IsCompleted)
                            {
                                live = true;
                                await SendInitialAsync(initial(), ct);
                            }
                        }
                        else
                        {
                            block.Add(line);
                        }
                        continue;
                    }
                    if (StartsWith(line, "%begin "))
                    {
                        block = [];
                        ownBlock = line.Length > 0 && line[^1] == (byte)'1';
                    }
                    else if (StartsWith(line, "%output "))
                    {
                        if (live)
                        {
                            await SendBinaryAsync(Unescape(line), ct);
                        }
                    }
                    else if (StartsWith(line, "%exit"))
                    {
                        return;
                    }
                }
                pending.Write(buffer, start, read - start);
            }
        }

        private async Task SendInitialAsync((byte[]? Scrollback, string? Cursor) initial, CancellationToken ct)
        {
            if (initial.Scrollback is { Length: > 0 } screen)
            {
                await SendBinaryAsync(screen, ct);
            }
            var parts = initial.Cursor?.Split(' ');
            if (parts is { Length: 2 } && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var x) && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var y))
            {
                await SendBinaryAsync(Encoding.ASCII.GetBytes($"\u001b[{y + 1};{x + 1}H"), ct);
            }
        }

        private async Task CommandAsync(string command, Action<List<byte[]>> onReply, CancellationToken ct)
        {
            await _commandLock.WaitAsync(ct);
            try
            {
                lock (_gate)
                {
                    _replies.Enqueue(onReply);
                }
                await client.StandardInput.BaseStream.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), ct);
                await client.StandardInput.BaseStream.FlushAsync(ct);
            }
            catch (IOException ex)
            {
                log.LogDebug("tmux control client for {Session} is gone: {Error}", session, ex.Message);
                throw;
            }
            finally
            {
                _commandLock.Release();
            }
        }

        private async Task SendBinaryAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            if (data.IsEmpty)
            {
                return;
            }
            await _sendLock.WaitAsync(ct);
            try
            {
                await socket.SendAsync(data, WebSocketMessageType.Binary, true, ct);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>The screen and history as the client should see it: lines joined with CRLF.</summary>
        private static byte[] Join(List<byte[]> lines)
        {
            var last = lines.Count;
            while (last > 0 && lines[last - 1].Length == 0)
            {
                last--;
            }
            var result = new MemoryStream();
            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0)
                {
                    result.Write("\r\n"u8);
                }
                if (i < last)
                {
                    result.Write(lines[i]);
                }
            }
            return result.ToArray();
        }

        private static bool StartsWith(byte[] line, string prefix) =>
            line.AsSpan().StartsWith(Encoding.ASCII.GetBytes(prefix));

        /// <summary><c>%output %&lt;pane&gt; &lt;data&gt;</c>: data with <c>\ooo</c> octal escapes for control bytes and backslash.</summary>
        internal static byte[] Unescape(byte[] line)
        {
            var space = Array.IndexOf(line, (byte)' ', "%output ".Length);
            if (space < 0)
            {
                return [];
            }
            var result = new byte[line.Length - space - 1];
            var n = 0;
            for (var i = space + 1; i < line.Length; i++)
            {
                if (line[i] == (byte)'\\' && i + 3 < line.Length && IsOctal(line[i + 1]) && IsOctal(line[i + 2]) && IsOctal(line[i + 3]))
                {
                    result[n++] = (byte)(((line[i + 1] - '0') << 6) | ((line[i + 2] - '0') << 3) | (line[i + 3] - '0'));
                    i += 3;
                }
                else
                {
                    result[n++] = line[i];
                }
            }
            return result.AsSpan(0, n).ToArray();
        }

        private static bool IsOctal(byte b) => b is >= (byte)'0' and <= (byte)'7';

        public void Dispose()
        {
            _sendLock.Dispose();
            _commandLock.Dispose();
        }
    }
}

internal static class TerminalEndpoints
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/pty", async c =>
        {
            var terminals = c.Service<TerminalManager>();
            await Http.WriteJsonAsync(c, await terminals.ListAsync(c.RequestAborted), SandboxdJsonContext.Default.TerminalSessionInfoArray);
        });
        v1.MapGet("/pty/{session}", c =>
        {
            var terminals = c.Service<TerminalManager>();
            var session = c.Route("session");
            return terminals.AttachAsync(c, session);
        });
        v1.MapDelete("/pty/{session}", async c =>
        {
            var terminals = c.Service<TerminalManager>();
            var session = c.Route("session");
            await terminals.KillAsync(session, c.RequestAborted);
            c.Response.StatusCode = 204;
        });
    }
}
